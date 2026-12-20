namespace Hst.Amiga.FileSystems.SmartFileSystem
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Blocks;
    using Core.Converters;
    using Exceptions;

    /// <summary>
    /// Reading and writing of smart file system blocks.
    /// </summary>
    internal static class Disk
    {
        /// <summary>
        /// Max bytes written with a single write, when writing adjacent metadata blocks.
        /// </summary>
        private const int MaxWriteSize = 128 * 1024;

        public static async Task<byte[]> ReadBlock(Volume volume, uint block)
        {
            if (block >= volume.TotalBlocks)
            {
                throw new IOException($"Block {block} is outside partition with {volume.TotalBlocks} blocks");
            }

            if (volume.Overlay.TryGetValue(block, out var overlayBytes))
            {
                var copy = new byte[overlayBytes.Length];
                Array.Copy(overlayBytes, copy, copy.Length);
                return copy;
            }

            var blockBytes = new byte[volume.BlockSize];
            await volume.Device.ReadAsync(volume.PartitionOffset + (long)block * volume.BlockSize, blockBytes, 0,
                blockBytes.Length);

            return blockBytes;
        }

        /// <summary>
        /// Write block directly to disk without using block cache.
        /// </summary>
        public static async Task WriteBlock(Volume volume, uint block, byte[] blockBytes)
        {
            EnsureWritable(volume, block, blockBytes);

            volume.Overlay.Remove(block);
            volume.BlockCache?.Invalidate(block);
            await volume.Device.WriteAsync(volume.PartitionOffset + (long)block * volume.BlockSize, blockBytes, 0,
                blockBytes.Length);
        }

        /// <summary>
        /// Write metadata block to block cache. It's written to disk, when volume is flushed.
        /// </summary>
        private static async Task WriteMetadataBlock(Volume volume, uint block, byte[] blockBytes)
        {
            if (volume.BlockCache == null)
            {
                await WriteBlock(volume, block, blockBytes);
                return;
            }

            EnsureWritable(volume, block, blockBytes);
            volume.BlockCache.Set(block, blockBytes, true);
        }

        private static void EnsureWritable(Volume volume, uint block, byte[] blockBytes)
        {
            if (volume.IsReadOnly)
            {
                throw new FileSystemException("Volume is mounted read only");
            }

            if (block >= volume.TotalBlocks)
            {
                throw new IOException($"Block {block} is outside partition with {volume.TotalBlocks} blocks");
            }

            if (blockBytes.Length != volume.BlockSize)
            {
                throw new ArgumentException($"Block bytes must be {volume.BlockSize} bytes", nameof(blockBytes));
            }
        }

        /// <summary>
        /// Read adjacent file data blocks with a single read.
        /// </summary>
        public static async Task ReadDataBlocks(Volume volume, uint block, int blocks, byte[] buffer, int offset)
        {
            EnsureDataBlocks(volume, block, blocks);

            if (volume.Overlay.Count > 0)
            {
                for (var i = 0; i < blocks; i++)
                {
                    var blockBytes = await ReadBlock(volume, block + (uint)i);
                    Array.Copy(blockBytes, 0, buffer, offset + i * volume.BlockSize, volume.BlockSize);
                }

                return;
            }

            await volume.Device.ReadAsync(volume.PartitionOffset + (long)block * volume.BlockSize, buffer, offset,
                blocks * volume.BlockSize);
        }

        /// <summary>
        /// Write adjacent file data blocks with a single write.
        /// </summary>
        public static async Task WriteDataBlocks(Volume volume, uint block, int blocks, byte[] buffer, int offset)
        {
            if (volume.IsReadOnly)
            {
                throw new FileSystemException("Volume is mounted read only");
            }

            EnsureDataBlocks(volume, block, blocks);

            volume.BlockCache?.Invalidate(block, blocks);
            await volume.Device.WriteAsync(volume.PartitionOffset + (long)block * volume.BlockSize, buffer, offset,
                blocks * volume.BlockSize);
        }

        private static void EnsureDataBlocks(Volume volume, uint block, int blocks)
        {
            if ((ulong)block + (ulong)blocks > volume.TotalBlocks)
            {
                throw new IOException(
                    $"Blocks {block} to {(ulong)block + (ulong)blocks - 1} are outside partition with {volume.TotalBlocks} blocks");
            }
        }

        /// <summary>
        /// Write changed metadata blocks to disk as a transaction, flushtransaction() in smart file system source.
        /// If writing is interrupted, the volume on disk is either unchanged or the transaction is reapplied, when the
        /// volume is mounted. Blocks are written without a transaction, if there is not enough free space for it.
        /// </summary>
        public static async Task Flush(Volume volume)
        {
            if (volume.IsReadOnly)
            {
                return;
            }

            if (volume.BlockCache != null && volume.BlockCache.DirtyCount > 0)
            {
                var dirtyBlocks = volume.BlockCache.GetDirtyBlocks();

                // file data must be on disk before metadata using it
                await volume.Device.FlushAsync();

                // a single block doesn't need a transaction
                var hasTransaction = dirtyBlocks.Count > 1 && await Transactions.Begin(volume, dirtyBlocks);

                await WriteBlocks(volume, dirtyBlocks.Select(x => (x.Sector, x.Bytes)).ToList());

                if (hasTransaction)
                {
                    await Transactions.End(volume);
                }

                foreach (var dirtyBlock in dirtyBlocks)
                {
                    volume.BlockCache.MarkClean(dirtyBlock);
                }

                volume.BlockCache.EvictCleanBlocks();
                volume.PendingFreeExtents.Clear();
            }

            await volume.Device.FlushAsync();
        }

        /// <summary>
        /// Flush volume, if it has many changed metadata blocks. Must only be called at the end of an operation, where
        /// metadata blocks are consistent.
        /// </summary>
        public static async Task FlushIfNeeded(Volume volume)
        {
            if (volume.BlockCache != null && (volume.BlockCache.DirtyCount >= Volume.MaxDirtyBlocks ||
                                              volume.PendingFreeExtents.Count >= Volume.MaxDirtyBlocks))
            {
                await Flush(volume);
            }
        }

        /// <summary>
        /// Write blocks directly to disk, where adjacent blocks are written with a single write.
        /// </summary>
        public static async Task WriteBlocks(Volume volume, IList<(uint Block, byte[] Bytes)> blocks)
        {
            var maxBlocks = Math.Max(1, MaxWriteSize / volume.BlockSize);
            var first = 0;
            while (first < blocks.Count)
            {
                var count = 1;
                while (first + count < blocks.Count && count < maxBlocks &&
                       blocks[first + count].Block == blocks[first].Block + (uint)count)
                {
                    count++;
                }

                var buffer = new byte[count * volume.BlockSize];
                for (var i = 0; i < count; i++)
                {
                    Array.Copy(blocks[first + i].Bytes, 0, buffer, i * volume.BlockSize, volume.BlockSize);
                }

                await volume.Device.WriteAsync(
                    volume.PartitionOffset + (long)blocks[first].Block * volume.BlockSize, buffer, 0, buffer.Length);
                first += count;
            }
        }

        /// <summary>
        /// Read metadata block and verify id, checksum and own block, readcachebuffercheck() in smart file system
        /// source. Blocks in block cache are already verified, so only the id is checked.
        /// </summary>
        public static async Task<byte[]> ReadCheckedBlock(Volume volume, uint block, uint id)
        {
            if (volume.BlockCache != null && volume.BlockCache.TryGet(block, out var cachedBytes))
            {
                if (BigEndianConverter.ConvertBytesToUInt32(cachedBytes, 0) != id)
                {
                    CheckBlock(cachedBytes, block, id);
                }

                return cachedBytes;
            }

            var blockBytes = await ReadBlock(volume, block);
            CheckBlock(blockBytes, block, id);
            volume.BlockCache?.Set(block, blockBytes, false);
            return blockBytes;
        }

        public static void CheckBlock(byte[] blockBytes, uint block, uint id)
        {
            var header = new RawBlock();
            BlockHelper.ReadHeader(blockBytes, header);

            if (header.Id != id)
            {
                throw new IOException(
                    $"Invalid block id '{BlockHelper.FormatId(header.Id)}' at block {block}, expected block id '{BlockHelper.FormatId(id)}'");
            }

            if (!ChecksumHelper.IsValid(blockBytes))
            {
                throw new IOException($"Invalid checksum for block '{BlockHelper.FormatId(id)}' at block {block}");
            }

            if (header.OwnBlock != block)
            {
                throw new IOException(
                    $"Invalid own block {header.OwnBlock} for block '{BlockHelper.FormatId(id)}' at block {block}");
            }
        }

        public static async Task<ObjectContainer> ReadObjectContainer(Volume volume, uint block)
        {
            return ObjectContainerParser.Parse(await ReadCheckedBlock(volume, block, Constants.ObjectContainerId),
                block == volume.RootBlock.RootObjectContainer);
        }

        public static async Task WriteObjectContainer(Volume volume, ObjectContainer objectContainer)
        {
            if (volume.RootBlock != null && objectContainer.OwnBlock == volume.RootBlock.RootObjectContainer &&
                objectContainer.RootInfo == null)
            {
                throw new IOException("Root object container must contain root info");
            }

            await WriteMetadataBlock(volume, objectContainer.OwnBlock,
                ObjectContainerBuilder.Build(objectContainer, volume.BlockSize));
        }

        public static async Task<HashTableBlock> ReadHashTable(Volume volume, uint block)
        {
            return HashTableBlockParser.Parse(await ReadCheckedBlock(volume, block, Constants.HashTableId));
        }

        public static async Task WriteHashTable(Volume volume, HashTableBlock hashTableBlock)
        {
            await WriteMetadataBlock(volume, hashTableBlock.OwnBlock, HashTableBlockBuilder.Build(hashTableBlock, volume.BlockSize));
        }

        public static async Task<SoftLinkBlock> ReadSoftLink(Volume volume, uint block)
        {
            return SoftLinkBlockParser.Parse(await ReadCheckedBlock(volume, block, Constants.SoftLinkId));
        }

        public static async Task WriteSoftLink(Volume volume, SoftLinkBlock softLinkBlock)
        {
            await WriteMetadataBlock(volume, softLinkBlock.OwnBlock, SoftLinkBlockBuilder.Build(softLinkBlock, volume.BlockSize));
        }

        public static async Task<NodeContainer> ReadNodeContainer(Volume volume, uint block)
        {
            return NodeContainerParser.Parse(await ReadCheckedBlock(volume, block, Constants.NodeContainerId));
        }

        public static async Task WriteNodeContainer(Volume volume, NodeContainer nodeContainer)
        {
            await WriteMetadataBlock(volume, nodeContainer.OwnBlock, NodeContainerBuilder.Build(nodeContainer, volume.BlockSize));
        }

        public static async Task<BNodeContainer> ReadBNodeContainer(Volume volume, uint block)
        {
            return BNodeContainerParser.Parse(await ReadCheckedBlock(volume, block, Constants.BNodeContainerId));
        }

        public static async Task WriteBNodeContainer(Volume volume, BNodeContainer bNodeContainer)
        {
            await WriteMetadataBlock(volume, bNodeContainer.OwnBlock, BNodeContainerBuilder.Build(bNodeContainer, volume.BlockSize));
        }

        public static async Task<AdminSpaceContainer> ReadAdminSpaceContainer(Volume volume, uint block)
        {
            return AdminSpaceContainerParser.Parse(await ReadCheckedBlock(volume, block, Constants.AdminSpaceContainerId));
        }

        public static async Task WriteAdminSpaceContainer(Volume volume, AdminSpaceContainer adminSpaceContainer)
        {
            await WriteMetadataBlock(volume, adminSpaceContainer.OwnBlock,
                AdminSpaceContainerBuilder.Build(adminSpaceContainer, volume.BlockSize));
        }

        public static async Task<BitmapBlock> ReadBitmapBlock(Volume volume, uint block)
        {
            return BitmapBlockParser.Parse(await ReadCheckedBlock(volume, block, Constants.BitmapId));
        }

        public static async Task WriteBitmapBlock(Volume volume, BitmapBlock bitmapBlock)
        {
            await WriteMetadataBlock(volume, bitmapBlock.OwnBlock, BitmapBlockBuilder.Build(bitmapBlock, volume.BlockSize));
        }

        public static async Task<RootInfo> ReadRootInfo(Volume volume)
        {
            return (await ReadObjectContainer(volume, volume.RootBlock.RootObjectContainer)).RootInfo;
        }

        public static async Task UpdateRootInfo(Volume volume, Action<RootInfo> update)
        {
            var rootContainer = await ReadObjectContainer(volume, volume.RootBlock.RootObjectContainer);
            update(rootContainer.RootInfo);
            await WriteObjectContainer(volume, rootContainer);
        }

        private class RawBlock : Block
        {
            public RawBlock() : base(0)
            {
            }
        }
    }
}
