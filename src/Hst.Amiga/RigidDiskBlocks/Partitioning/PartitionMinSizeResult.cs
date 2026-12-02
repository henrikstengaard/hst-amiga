namespace Hst.Amiga.RigidDiskBlocks.Partitioning
{
    using System.Collections.Generic;

    /// <summary>
    /// Result of calculating the min size a partition can be shrunk to.
    /// </summary>
    public class PartitionMinSizeResult
    {
        /// <summary>
        /// Min size is calculated without errors.
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// Errors, which prevented calculating min size, e.g. file system has errors.
        /// </summary>
        public IList<string> Errors { get; set; } = new List<string>();

        /// <summary>
        /// Messages, e.g. why the partition can't be shrunk.
        /// </summary>
        public IList<string> Messages { get; set; } = new List<string>();

        /// <summary>
        /// Min number of cylinders partition can be shrunk to. Same as current number of cylinders, if partition
        /// can't be shrunk.
        /// </summary>
        public uint MinCylinders { get; set; }

        /// <summary>
        /// Size of min number of cylinders in bytes.
        /// </summary>
        public long MinSize { get; set; }

        /// <summary>
        /// Partition block, which is not changed.
        /// </summary>
        public PartitionBlock PartitionBlock { get; set; }
    }
}
