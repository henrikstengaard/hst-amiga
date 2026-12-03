namespace Hst.Amiga.FileSystems.FastFileSystem.Resizer
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Blocks;
    using Core.Converters;
    using Doctor;
    using RigidDiskBlocks;
    using RigidDiskBlocks.Partitioning;
    using Constants = FastFileSystem.Constants;

    /// <summary>
    /// Resize partition with Fast File System. File system is expanded or shrunk within the cylinders available
    /// before and after the partition. When shrinking, blocks used in the area cut off are relocated to free
    /// blocks. Root block is moved to the middle of the resized volume and bitmap is rebuilt.
    /// </summary>
    public static class FastFileSystemResizer
    {
        private const int OffsetChecksum = 0x14;

        /// <summary>
        /// Max size of blocks copied at a time.
        /// </summary>
        private const int CopyChunkSize = 1024 * 1024;

        /// <summary>
        /// Resize partition to new cylinders. File system is checked before and after the resize.
        /// </summary>
        /// <param name="stream">Stream with disk containing rigid disk block.</param>
        /// <param name="partitionNumber">Partition number starting from 1.</param>
        /// <param name="options">Resize options.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        public static Task<PartitionOperationResult> Resize(Stream stream, int partitionNumber,
            PartitionResizeOptions options, CancellationToken cancellationToken = default) =>
            PartitionOperation.Resize(stream, FastFileSystemPartition.Instance, partitionNumber, options,
                cancellationToken);

        /// <summary>
        /// Get min size partition can be shrunk to. File system is checked first and nothing is written. Min size is
        /// the same, if low cylinder of partition is changed as well. A partition shrunk to min size has little or no
        /// free space left.
        /// </summary>
        /// <param name="stream">Stream with disk containing rigid disk block.</param>
        /// <param name="partitionNumber">Partition number starting from 1.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        public static Task<PartitionMinSizeResult> GetMinSize(Stream stream, int partitionNumber,
            CancellationToken cancellationToken = default) =>
            PartitionOperation.GetMinSize(stream, FastFileSystemPartition.Instance, partitionNumber, cancellationToken);

        internal static async Task<uint> GetMinCylinders(Stream stream, PartitionBlock partitionBlock,
            CancellationToken cancellationToken)
        {
            var volume = DoctorVolume.Open(stream, partitionBlock);
            var io = new PartitionBlockIo(stream, volume.PartitionStartOffset, volume.BlockSize, cancellationToken);
            var dosType = await ReadDosType(io, partitionBlock);
            var walker = new FastFileSystemBlockWalker(io, dosType, volume.RootBlock, volume.Blocks);
            var usedBlocks = await FindUsedBlocks(walker, new BitArray((int)volume.Blocks), volume.Reserved,
                cancellationToken);

            bool Fits(uint cylinders)
            {
                var blocks = OpenResized(stream, partitionBlock, cylinders, dosType).Blocks;
                return blocks > volume.Reserved + 2 &&
                       CalculateRequiredBlocks(usedBlocks, blocks, volume.BlockSize).Required <=
                       blocks - volume.Reserved;
            }

            var tooSmall = 0U;
            var min = partitionBlock.HighCyl - partitionBlock.LowCyl + 1;
            while (min - tooSmall > 1)
            {
                var middle = tooSmall + (min - tooSmall) / 2;
                if (Fits(middle))
                {
                    min = middle;
                }
                else
                {
                    tooSmall = middle;
                }
            }

            return min;
        }

        private static DoctorVolume OpenResized(Stream stream, PartitionBlock partitionBlock, uint cylinders,
            uint dosType) =>
            DoctorVolume.Open(stream, partitionBlock.LowCyl, partitionBlock.LowCyl + cylinders - 1,
                partitionBlock.Surfaces, partitionBlock.BlocksPerTrack, partitionBlock.Reserved,
                partitionBlock.BlockSize, partitionBlock.FileSystemBlockSize, dosType);

        /// <summary>
        /// Find blocks used by entries and data, excl. root and bitmap blocks. Returns number of blocks used.
        /// </summary>
        private static async Task<long> FindUsedBlocks(FastFileSystemBlockWalker walker, BitArray used, uint reserved,
            CancellationToken cancellationToken)
        {
            long usedBlocks = 0;
            await walker.Walk(block =>
            {
                if (block < reserved || used[(int)block])
                {
                    throw new PartitionOperationException(
                        $"Block {block} is used more than once or in reserved area, run doctor to repair");
                }

                used[(int)block] = true;
                usedBlocks++;
            }, null, cancellationToken);
            return usedBlocks;
        }

        /// <summary>
        /// Calculate bitmap blocks, bitmap extension blocks and total blocks required incl. root block for volume
        /// with number of blocks.
        /// </summary>
        private static (int BitmapCount, int ExtensionCount, long Required) CalculateRequiredBlocks(long usedBlocks,
            uint blocks, int blockSize)
        {
            var bitmapBitsPerBlock = (blockSize / 4 - 1) * 32;
            var bitmapPointersPerExtensionBlock = blockSize / 4 - 1;
            var bitmapCount = (int)((blocks + (long)bitmapBitsPerBlock - 1) / bitmapBitsPerBlock);
            var extensionCount = bitmapCount > Constants.BM_SIZE
                ? (bitmapCount - Constants.BM_SIZE + bitmapPointersPerExtensionBlock - 1) /
                  bitmapPointersPerExtensionBlock
                : 0;

            return (bitmapCount, extensionCount, usedBlocks + 1 + bitmapCount + extensionCount);
        }

        internal static async Task ResizeInPlace(Stream stream, PartitionBlock partitionBlock, uint newCylinders,
            bool dryRun, IList<string> messages, IProgress<PartitionOperationProgress> progress,
            CancellationToken cancellationToken)
        {
            var oldVolume = DoctorVolume.Open(stream, partitionBlock);
            var blockSize = oldVolume.BlockSize;
            var io = new PartitionBlockIo(stream, oldVolume.PartitionStartOffset, blockSize, cancellationToken);
            var dosType = await ReadDosType(io, partitionBlock);

            var newVolume = OpenResized(stream, partitionBlock, newCylinders, dosType);

            var reserved = oldVolume.Reserved;
            var oldBlocks = oldVolume.Blocks;
            var newBlocks = newVolume.Blocks;
            var oldRoot = oldVolume.RootBlock;
            var newRoot = newVolume.RootBlock;
            var maxBlocks = Math.Max(oldBlocks, newBlocks);

            if (newBlocks <= reserved + 2)
            {
                throw new PartitionOperationException($"New size of {newBlocks} blocks is too small");
            }

            /* pass 1: find blocks used */
            var walker = new FastFileSystemBlockWalker(io, dosType, oldRoot, oldBlocks);
            var used = new BitArray((int)maxBlocks);
            var usedBlocks = await FindUsedBlocks(walker, used, reserved, cancellationToken);

            /* calculate bitmap blocks for new size */
            var bitmapBitsPerBlock = (blockSize / 4 - 1) * 32;
            var bitmapPointersPerExtensionBlock = blockSize / 4 - 1;
            var (bitmapCount, extensionCount, required) = CalculateRequiredBlocks(usedBlocks, newBlocks, blockSize);
            var available = newBlocks - reserved;
            if (required > available)
            {
                throw new PartitionOperationException(
                    $"Fast File System uses {required} blocks incl. root and bitmap blocks, which doesn't fit in new size with {available} blocks");
            }

            /* blocks to relocate: used blocks after new end and block used at new root block */
            var relocate = new List<uint>();
            for (var block = newBlocks; block < maxBlocks; block++)
            {
                if (used[(int)block])
                {
                    relocate.Add(block);
                }
            }

            if (newRoot != oldRoot && used[(int)newRoot])
            {
                relocate.Add(newRoot);
            }

            /* blocks used after resize */
            var final = new BitArray((int)newBlocks);
            for (var block = reserved; block < newBlocks; block++)
            {
                final[(int)block] = used[(int)block];
            }

            final[(int)newRoot] = true;

            /* allocate free blocks after root block first, then free blocks before root block. blocks are never freed, so
             * search continues after last block allocated instead of searching all blocks for each block allocated */
            var nextAfterRoot = newRoot + 1;
            var nextBeforeRoot = reserved;

            uint Allocate()
            {
                while (nextAfterRoot < newBlocks)
                {
                    var block = nextAfterRoot++;
                    if (!final[(int)block])
                    {
                        final[(int)block] = true;
                        return block;
                    }
                }

                while (nextBeforeRoot < newRoot)
                {
                    var block = nextBeforeRoot++;
                    if (!final[(int)block])
                    {
                        final[(int)block] = true;
                        return block;
                    }
                }

                throw new PartitionOperationException("No free blocks to relocate blocks");
            }

            var bitmapBlocks = new uint[bitmapCount];
            for (var i = 0; i < bitmapCount; i++)
            {
                bitmapBlocks[i] = Allocate();
            }

            var extensionBlocks = new uint[extensionCount];
            for (var i = 0; i < extensionCount; i++)
            {
                extensionBlocks[i] = Allocate();
            }

            var map = new Dictionary<uint, uint>();
            foreach (var block in relocate)
            {
                map[block] = Allocate();
            }

            if (oldRoot != newRoot)
            {
                map[oldRoot] = newRoot;
            }

            messages.Add(
                $"Resize Fast File System from {oldBlocks} to {newBlocks} blocks, root block {oldRoot} -> {newRoot}, relocate {relocate.Count} blocks, {bitmapCount} bitmap blocks");

            if (dryRun)
            {
                return;
            }

            /* pass 2: find block pointers to relocated blocks */
            var references = new List<(uint Holder, int Offset, uint Target)>();
            await walker.Walk(null, (holder, offset, target) =>
            {
                if (map.ContainsKey(target))
                {
                    references.Add((holder, offset, target));
                }
            }, cancellationToken);

            /* changed blocks by new block number */
            var changed = new Dictionary<uint, byte[]>();

            async Task<byte[]> GetForChange(uint block)
            {
                var newBlock = map.TryGetValue(block, out var mapped) ? mapped : block;
                if (!changed.TryGetValue(newBlock, out var data))
                {
                    data = await io.Read(block);
                    changed[newBlock] = data;
                }

                return data;
            }

            foreach (var reference in references)
            {
                var data = await GetForChange(reference.Holder);
                SetUInt32(data, reference.Offset, map[reference.Target]);
            }

            /* root block */
            var root = await GetForChange(oldRoot);
            if (!walker.UseDirCache && GetUInt32(root, blockSize - 0x08) == oldRoot)
            {
                /* root block extension set to root block by formatter is kept pointing to root block */
                SetUInt32(root, blockSize - 0x08, newRoot);
            }

            for (var i = 0; i < Constants.BM_SIZE; i++)
            {
                SetUInt32(root, blockSize - 0xc4 + i * 4, i < bitmapCount ? bitmapBlocks[i] : 0);
            }

            SetUInt32(root, blockSize - 0x60, extensionCount > 0 ? extensionBlocks[0] : 0);
            SetUInt32(root, blockSize - 0xc8, Constants.BM_VALID);

            foreach (var data in changed.Values)
            {
                ChecksumHelper.UpdateChecksum(data, OffsetChecksum);
            }

            /* bitmap blocks, bit set means free */
            var bitmapData = new byte[bitmapCount][];
            var bitsInBitmap = newBlocks - reserved;
            for (var i = 0; i < bitmapCount; i++)
            {
                var data = new byte[blockSize];
                var start = (long)i * bitmapBitsPerBlock;
                for (var bit = 0; bit < bitmapBitsPerBlock && start + bit < bitsInBitmap; bit++)
                {
                    if (final[(int)(reserved + start + bit)])
                    {
                        continue;
                    }

                    var offset = 4 + bit / 32 * 4;
                    SetUInt32(data, offset, GetUInt32(data, offset) | (1U << (bit % 32)));
                }

                ChecksumHelper.UpdateChecksum(data, 0);
                bitmapData[i] = data;
            }

            /* bitmap extension blocks */
            var extensionData = new byte[extensionCount][];
            for (var e = 0; e < extensionCount; e++)
            {
                var data = new byte[blockSize];
                for (var i = 0; i < bitmapPointersPerExtensionBlock; i++)
                {
                    var index = Constants.BM_SIZE + e * bitmapPointersPerExtensionBlock + i;
                    if (index >= bitmapCount)
                    {
                        break;
                    }

                    SetUInt32(data, i * 4, bitmapBlocks[index]);
                }

                SetUInt32(data, blockSize - 4, e < extensionCount - 1 ? extensionBlocks[e + 1] : 0);
                extensionData[e] = data;
            }

            /* boot block root pointer */
            byte[] bootBlock = null;
            if (oldRoot != newRoot && reserved * blockSize >= 1024)
            {
                bootBlock = await io.Read(0, 1024 / blockSize);
                if (GetUInt32(bootBlock, 8) == oldRoot)
                {
                    var checksumValid = BootBlockChecksumHelper.CalculateChecksum(bootBlock) ==
                                        BigEndianConverter.ConvertBytesToInt32(bootBlock, 4);
                    SetUInt32(bootBlock, 8, newRoot);
                    if (checksumValid)
                    {
                        BootBlockChecksumHelper.UpdateChecksum(bootBlock, 4);
                    }
                }
                else
                {
                    bootBlock = null;
                }
            }

            /* write relocated blocks not changed, e.g. data blocks. destination blocks are free */
            var copies = CreateCopies(map, changed, oldRoot, CopyChunkSize / blockSize);
            var copyProgress = new PartitionCopyProgress(progress, PartitionOperationPhase.ResizeFileSystem,
                copies.Sum(x => (long)x.Count) * blockSize);
            foreach (var copy in copies)
            {
                await io.Copy(copy.Source, copy.Destination, copy.Count);
                copyProgress.Add((long)copy.Count * blockSize);
            }

            /* write changed blocks, root block is written last */
            foreach (var entry in changed.Where(x => x.Key != newRoot).OrderBy(x => x.Key))
            {
                await io.Write(entry.Key, entry.Value);
            }

            for (var e = 0; e < extensionCount; e++)
            {
                await io.Write(extensionBlocks[e], extensionData[e]);
            }

            for (var i = 0; i < bitmapCount; i++)
            {
                await io.Write(bitmapBlocks[i], bitmapData[i]);
            }

            await io.Write(newRoot, changed[newRoot]);

            if (bootBlock != null)
            {
                await io.Write(0, bootBlock);
            }

            await io.Flush();
        }

        /// <summary>
        /// Create copies of relocated blocks not changed, where adjacent blocks are copied together. Changed blocks
        /// between them are copied as well, e.g. file extension blocks between data blocks of a file, as they are
        /// written to the same destination blocks afterwards. Root block is never copied.
        /// </summary>
        private static List<(uint Source, uint Destination, int Count)> CreateCopies(
            IReadOnlyDictionary<uint, uint> map, IReadOnlyDictionary<uint, byte[]> changed, uint oldRoot, int maxCount)
        {
            var copies = new List<(uint Source, uint Destination, int Count)>();

            bool IsRelocatedTogether(uint source, uint destination, int from, int to)
            {
                for (var i = (uint)from; i < to; i++)
                {
                    if (source + i == oldRoot || !map.TryGetValue(source + i, out var mapped) ||
                        mapped != destination + i)
                    {
                        return false;
                    }
                }

                return true;
            }

            foreach (var entry in map.Where(x => !changed.ContainsKey(x.Value)).OrderBy(x => x.Key))
            {
                if (copies.Count > 0)
                {
                    var last = copies[copies.Count - 1];
                    var distance = entry.Key - last.Source;
                    if (distance < maxCount && entry.Value == last.Destination + distance &&
                        IsRelocatedTogether(last.Source, last.Destination, last.Count, (int)distance))
                    {
                        copies[copies.Count - 1] = (last.Source, last.Destination, (int)distance + 1);
                        continue;
                    }
                }

                copies.Add((entry.Key, entry.Value, 1));
            }

            return copies;
        }

        /// <summary>
        /// Read dos type from boot block, partition dos type is used if boot block doesn't have a Fast File
        /// System dos type.
        /// </summary>
        private static async Task<uint> ReadDosType(PartitionBlockIo io, PartitionBlock partitionBlock)
        {
            var bootBlock = await io.Read(0);
            var dosType = GetUInt32(bootBlock, 0);
            if ((dosType & 0xffffff00) == 0x444f5300 && (dosType & 0xff) <= 7)
            {
                return dosType;
            }

            return BigEndianConverter.ConvertBytesToUInt32(partitionBlock.DosType);
        }

        private static uint GetUInt32(byte[] data, int offset) =>
            BigEndianConverter.ConvertBytesToUInt32(data, offset);

        private static void SetUInt32(byte[] data, int offset, uint value) =>
            BigEndianConverter.ConvertUInt32ToBytes(value, data, offset);
    }
}
