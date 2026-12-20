namespace Hst.Amiga.FileSystems.SmartFileSystem
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Blocks;
    using Core.Converters;
    using BlockCache = FastFileSystem.BlockCache;

    /// <summary>
    /// Transactions, see fs/transactions.c in smart file system source.
    /// Smart file system writes changes to metadata blocks as a transaction stored in transaction storage blocks
    /// before writing them in place. If writing is interrupted, the transaction failure block points to the
    /// transaction storage blocks and the transaction must be reapplied when the volume is mounted.
    /// Changed metadata blocks in block cache are written as a transaction, when volume is flushed.
    /// </summary>
    internal static class Transactions
    {
        internal class Operation
        {
            public uint Block { get; set; }
            public byte Bits { get; set; }
            public byte[] Data { get; set; }
        }

        /// <summary>
        /// Block number of transaction ok or failure block.
        /// </summary>
        public static uint GetTransactionBlock(RootBlock rootBlock) => rootBlock.RootObjectContainer + 2;

        /// <summary>
        /// Check for and replay pending transaction, checkfortransaction() in smart file system source.
        /// If stream is not writable, replayed blocks are kept in volume overlay.
        /// </summary>
        /// <returns>True if a pending transaction was replayed.</returns>
        public static async Task<bool> CheckForTransaction(Volume volume)
        {
            var transactionBlock = GetTransactionBlock(volume.RootBlock);
            var blockBytes = await Disk.ReadBlock(volume, transactionBlock);

            var ownBlock = BigEndianConverter.ConvertBytesToUInt32(blockBytes, 8);
            if (!ChecksumHelper.IsValid(blockBytes) || ownBlock != transactionBlock)
            {
                throw new IOException($"Invalid checksum or own block for transaction block {transactionBlock}");
            }

            var id = BigEndianConverter.ConvertBytesToUInt32(blockBytes, 0);
            if (id != Constants.TransactionFailureId)
            {
                return false;
            }

            var transactionFailureBlock = TransactionBlockParser.ParseFailure(blockBytes);
            var operations = await LoadTransaction(volume, transactionFailureBlock.FirstTransaction);

            foreach (var operation in operations)
            {
                if ((operation.Bits & Constants.OperationDelete) != 0)
                {
                    continue;
                }

                var baseBytes = (operation.Bits & Constants.OperationEmpty) != 0
                    ? new byte[volume.BlockSize]
                    : await Disk.ReadBlock(volume, operation.Block);
                Uncompress(baseBytes, operation.Data);
                await WriteOrOverlay(volume, operation.Block, baseBytes);
            }

            var transactionOkBlock = new TransactionOkBlock { OwnBlock = transactionBlock };
            await WriteOrOverlay(volume, transactionBlock,
                TransactionBlockBuilder.BuildOk(transactionOkBlock, volume.BlockSize));

            volume.Logs.Add($"Pending transaction from block {transactionFailureBlock.FirstTransaction} with {operations.Count} operations was reapplied");
            return true;
        }

        private static async Task WriteOrOverlay(Volume volume, uint block, byte[] blockBytes)
        {
            if (volume.IsReadOnly)
            {
                volume.Overlay[block] = blockBytes;
                return;
            }

            await Disk.WriteBlock(volume, block, blockBytes);
        }

        /// <summary>
        /// Write changed blocks to transaction storage blocks and then the transaction failure block pointing to them,
        /// so the transaction is reapplied, if writing the blocks in place is interrupted. Transaction storage blocks
        /// are written to free blocks without marking them used, savetransaction() in smart file system source.
        /// </summary>
        /// <returns>False if there are not enough free blocks for the transaction and nothing is written.</returns>
        public static async Task<bool> Begin(Volume volume, IEnumerable<BlockCache.CachedBlock> dirtyBlocks)
        {
            var data = BuildOperations(dirtyBlocks.Select(x => (x.Sector, x.Bytes)));
            var storageSize = volume.BlockSize - Constants.TransactionStorageHeaderSize;
            var storageBlocks = Bitmap.FindFreeBlocksOnDisk(volume, (data.Length + storageSize - 1) / storageSize);
            if (storageBlocks == null)
            {
                return false;
            }

            var blocks = new List<(uint Block, byte[] Bytes)>(storageBlocks.Count);
            for (var i = 0; i < storageBlocks.Count; i++)
            {
                var storageBlock = new TransactionStorageBlock
                {
                    OwnBlock = storageBlocks[i],
                    Next = i < storageBlocks.Count - 1 ? storageBlocks[i + 1] : 0,
                    Data = new byte[Math.Min(storageSize, data.Length - i * storageSize)]
                };
                Array.Copy(data, i * storageSize, storageBlock.Data, 0, storageBlock.Data.Length);
                blocks.Add((storageBlock.OwnBlock, TransactionBlockBuilder.BuildStorage(storageBlock, volume.BlockSize)));
            }

            await Disk.WriteBlocks(volume, blocks);
            await volume.Device.FlushAsync();

            // storage blocks must not be overwritten, if writing fails before transaction ends
            foreach (var block in storageBlocks)
            {
                volume.PendingFreeExtents.Add((block, 1));
            }

            var transactionBlock = GetTransactionBlock(volume.RootBlock);
            await Disk.WriteBlock(volume, transactionBlock, TransactionBlockBuilder.BuildFailure(
                new TransactionFailureBlock { OwnBlock = transactionBlock, FirstTransaction = storageBlocks[0] },
                volume.BlockSize));
            await volume.Device.FlushAsync();

            return true;
        }

        /// <summary>
        /// End transaction by writing transaction ok block, when all blocks are written in place,
        /// removetransactionfailure() in smart file system source.
        /// </summary>
        public static async Task End(Volume volume)
        {
            await volume.Device.FlushAsync();

            var transactionBlock = GetTransactionBlock(volume.RootBlock);
            await Disk.WriteBlock(volume, transactionBlock, TransactionBlockBuilder.BuildOk(
                new TransactionOkBlock { OwnBlock = transactionBlock }, volume.BlockSize));
        }

        /// <summary>
        /// Build operations (struct OperationInformation) replacing blocks, see <see cref="ParseOperations"/>.
        /// </summary>
        public static byte[] BuildOperations(IEnumerable<(uint Block, byte[] Bytes)> blocks)
        {
            using (var stream = new MemoryStream())
            {
                foreach (var block in blocks)
                {
                    var data = Compress(block.Bytes);
                    stream.WriteByte((byte)(data.Length >> 8));
                    stream.WriteByte((byte)data.Length);
                    stream.WriteByte((byte)(block.Block >> 24));
                    stream.WriteByte((byte)(block.Block >> 16));
                    stream.WriteByte((byte)(block.Block >> 8));
                    stream.WriteByte((byte)block.Block);
                    stream.WriteByte(Constants.OperationEmpty);
                    stream.Write(data, 0, data.Length);

                    // pad, so next operation starts at even offset
                    if ((data.Length & 1) == 0)
                    {
                        stream.WriteByte(0);
                    }
                }

                return stream.ToArray();
            }
        }

        /// <summary>
        /// Compress block to transaction operation data, which is uncompressed to an empty block. Only longs not zero
        /// are stored, see <see cref="Uncompress"/>.
        /// </summary>
        public static byte[] Compress(byte[] blockBytes)
        {
            var longs = blockBytes.Length / 4;
            using (var stream = new MemoryStream(blockBytes.Length + longs / 64 + 1))
            {
                var index = 0;
                while (index < longs)
                {
                    var isZero = IsZeroLong(blockBytes, index);
                    var count = 1;
                    while (count < 64 && index + count < longs && IsZeroLong(blockBytes, index + count) == isZero)
                    {
                        count++;
                    }

                    stream.WriteByte((byte)((isZero ? 0x00 : 0xc0) | (count - 1)));
                    if (!isZero)
                    {
                        stream.Write(blockBytes, index * 4, count * 4);
                    }

                    index += count;
                }

                return stream.ToArray();
            }
        }

        private static bool IsZeroLong(byte[] blockBytes, int index)
        {
            var offset = index * 4;
            return blockBytes[offset] == 0 && blockBytes[offset + 1] == 0 && blockBytes[offset + 2] == 0 &&
                   blockBytes[offset + 3] == 0;
        }

        /// <summary>
        /// Load operations from transaction storage blocks, loadtransaction() in smart file system source.
        /// </summary>
        public static async Task<IList<Operation>> LoadTransaction(Volume volume, uint block)
        {
            // concatenate data from transaction storage blocks, operations can span blocks
            var data = new List<byte>();
            var visited = new HashSet<uint>();
            while (block != 0 && visited.Add(block))
            {
                var storageBlock = TransactionBlockParser.ParseStorage(
                    await Disk.ReadCheckedBlock(volume, block, Constants.TransactionStorageId));
                data.AddRange(storageBlock.Data);
                block = storageBlock.Next;
            }

            return ParseOperations(data.ToArray());
        }

        /// <summary>
        /// Parse operations (struct OperationInformation) from transaction data.
        /// Each operation has length (UWORD), block (ULONG), bits (UBYTE) and compressed data of length bytes
        /// padded so operations starts at even offsets. Length of 0 indicates end of operations.
        /// </summary>
        public static IList<Operation> ParseOperations(byte[] data)
        {
            var operations = new List<Operation>();
            var offset = 0;
            while (offset + 7 <= data.Length)
            {
                var length = BigEndianConverter.ConvertBytesToUInt16(data, offset);
                if (length == 0)
                {
                    break;
                }

                if (offset + 7 + length > data.Length)
                {
                    throw new IOException("Transaction data is truncated");
                }

                var operation = new Operation
                {
                    Block = BigEndianConverter.ConvertBytesToUInt32(data, offset + 2),
                    Bits = data[offset + 6],
                    Data = new byte[length]
                };
                Array.Copy(data, offset + 7, operation.Data, 0, length);
                operations.Add(operation);

                offset += (length | 1) + 7;
            }

            return operations;
        }

        /// <summary>
        /// Uncompress transaction operation data into block, uncompress() with LONGCOMPRESSION in smart file system source.
        /// Each code byte is followed by n = (code &amp; 0x3f) + 1 longs:
        /// 00xxxxxx = clear n longs, 01xxxxxx = skip n longs, 10xxxxxx = set n longs to 0xffffffff,
        /// 11xxxxxx = copy n longs following code byte.
        /// </summary>
        public static void Uncompress(byte[] blockBytes, byte[] data)
        {
            var dest = 0;
            var src = 0;
            while (src < data.Length)
            {
                var code = data[src++];
                var count = ((code & 0x3f) + 1) * 4;

                switch (code & 0xc0)
                {
                    case 0x40:
                        dest += count;
                        break;
                    case 0x80:
                        for (var i = 0; i < count && dest < blockBytes.Length; i++)
                        {
                            blockBytes[dest++] = 0xff;
                        }

                        break;
                    case 0x00:
                        for (var i = 0; i < count && dest < blockBytes.Length; i++)
                        {
                            blockBytes[dest++] = 0;
                        }

                        break;
                    default:
                        for (var i = 0; i < count && dest < blockBytes.Length && src < data.Length; i++)
                        {
                            blockBytes[dest++] = data[src++];
                        }

                        break;
                }
            }
        }
    }
}
