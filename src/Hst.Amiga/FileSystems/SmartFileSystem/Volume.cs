namespace Hst.Amiga.FileSystems.SmartFileSystem
{
    using System.Collections.Generic;
    using System.IO;
    using BlockDevices;
    using Blocks;
    using BlockCache = FastFileSystem.BlockCache;

    /// <summary>
    /// Mounted smart file system volume state.
    /// </summary>
    internal class Volume
    {
        private Stream stream;
        private BlockDevice device;

        public Stream Stream
        {
            get => stream;
            set
            {
                stream = value;
                device = null;
            }
        }

        /// <summary>
        /// Block device used for all block I/O on stream
        /// </summary>
        public BlockDevice Device => device ?? (device = BlockDevice.Create(stream));

        /// <summary>
        /// Byte offset of partition start in stream.
        /// </summary>
        public long PartitionOffset { get; set; }

        public int BlockSize { get; set; }
        public uint TotalBlocks { get; set; }

        /// <summary>
        /// Shift to convert between block number and 32 byte offsets used by node index containers.
        /// </summary>
        public int ShiftsBlock32 { get; set; }

        public RootBlock RootBlock { get; set; }
        public bool CaseSensitive { get; set; }

        public BitmapBlock[] BitmapBlocks { get; set; }
        public int BlocksInBitmap { get; set; }
        public uint FreeBlocks { get; set; }

        /// <summary>
        /// Block where search for free data blocks starts.
        /// </summary>
        public uint RovingPointer { get; set; }

        /// <summary>
        /// Blocks overriding blocks in stream, used when a pending transaction is replayed on a read-only stream.
        /// </summary>
        public IDictionary<uint, byte[]> Overlay { get; }

        /// <summary>
        /// Max number of metadata blocks cached. Changed blocks are kept until volume is flushed and can exceed it.
        /// </summary>
        public const int BlockCacheSize = 1024;

        /// <summary>
        /// Number of changed metadata blocks or extents freed, that flushes volume at the end of an operation.
        /// </summary>
        public const int MaxDirtyBlocks = 512;

        /// <summary>
        /// Write-back cache of metadata blocks. Null when formatting and mounting, where blocks are read and written
        /// directly.
        /// </summary>
        public BlockCache BlockCache { get; set; }

        /// <summary>
        /// Extents free in bitmap, but still used by the volume on disk until it's flushed. Writing file data or
        /// transactions to them before that would damage the volume on disk, if it's never flushed.
        /// </summary>
        public List<(uint Start, uint Count)> PendingFreeExtents { get; }

        public IList<string> Logs { get; }

        public Volume()
        {
            Overlay = new Dictionary<uint, byte[]>();
            PendingFreeExtents = new List<(uint Start, uint Count)>();
            Logs = new List<string>();
            BitmapBlocks = System.Array.Empty<BitmapBlock>();
        }

        public bool IsReadOnly => !Stream.CanWrite;
    }
}
