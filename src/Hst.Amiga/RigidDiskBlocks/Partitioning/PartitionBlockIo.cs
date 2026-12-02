namespace Hst.Amiga.RigidDiskBlocks.Partitioning
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Raw block access to file system blocks in a partition. Block numbers are relative to start of partition.
    /// </summary>
    internal class PartitionBlockIo
    {
        private readonly Stream stream;
        private readonly CancellationToken cancellationToken;
        private readonly Dictionary<(uint Block, int Count), byte[]> cache;

        /// <summary>
        /// Create block access.
        /// </summary>
        /// <param name="stream">Stream with disk.</param>
        /// <param name="partitionStartOffset">Offset of partition in stream.</param>
        /// <param name="blockSize">Block size.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <param name="readOnlyCache">Keep blocks read in memory, so they are only read from disk once when
        /// planning several times. Blocks can't be written.</param>
        public PartitionBlockIo(Stream stream, long partitionStartOffset, int blockSize,
            CancellationToken cancellationToken, bool readOnlyCache = false)
        {
            this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
            PartitionStartOffset = partitionStartOffset;
            BlockSize = blockSize;
            this.cancellationToken = cancellationToken;
            cache = readOnlyCache ? new Dictionary<(uint Block, int Count), byte[]>() : null;
        }

        public long PartitionStartOffset { get; }
        public int BlockSize { get; }

        public Task<byte[]> Read(uint block) => Read(block, 1);

        public async Task<byte[]> Read(uint block, int count)
        {
            if (cache == null)
            {
                return await ReadFromStream(block, count);
            }

            if (!cache.TryGetValue((block, count), out var data))
            {
                data = await ReadFromStream(block, count);
                cache[(block, count)] = data;
            }

            /* data read is changed by callers */
            return (byte[])data.Clone();
        }

        private async Task<byte[]> ReadFromStream(uint block, int count)
        {
            var size = count * BlockSize;
            var buffer = new byte[size];
            stream.Seek(PartitionStartOffset + (long)block * BlockSize, SeekOrigin.Begin);
            var offset = 0;
            while (offset < size)
            {
                var read = await stream.ReadAsync(buffer, offset, size - offset, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            return buffer;
        }

        public async Task Write(uint block, byte[] data)
        {
            if (cache != null)
            {
                throw new InvalidOperationException("Blocks can't be written with read only cache");
            }

            stream.Seek(PartitionStartOffset + (long)block * BlockSize, SeekOrigin.Begin);
            await stream.WriteAsync(data, 0, data.Length, cancellationToken);
        }

        /// <summary>
        /// Copy blocks within partition. Source and destination must not overlap.
        /// </summary>
        public async Task Copy(uint sourceBlock, uint destinationBlock, int count = 1)
        {
            var data = await Read(sourceBlock, count);
            await Write(destinationBlock, data);
        }

        public Task Flush() => stream.FlushAsync(cancellationToken);
    }
}
