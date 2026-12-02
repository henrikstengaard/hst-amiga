namespace Hst.Amiga.RigidDiskBlocks.Partitioning
{
    /// <summary>
    /// Progress of moving or resizing a partition. Reported when a phase starts and while partition data is copied.
    /// </summary>
    public class PartitionOperationProgress
    {
        /// <summary>
        /// Current phase.
        /// </summary>
        public PartitionOperationPhase Phase { get; }

        /// <summary>
        /// Number of bytes copied so far in current phase.
        /// </summary>
        public long BytesProcessed { get; }

        /// <summary>
        /// Total number of bytes to copy in current phase. 0, if not known or phase doesn't copy data.
        /// </summary>
        public long BytesTotal { get; }

        public PartitionOperationProgress(PartitionOperationPhase phase, long bytesProcessed = 0, long bytesTotal = 0)
        {
            Phase = phase;
            BytesProcessed = bytesProcessed;
            BytesTotal = bytesTotal;
        }
    }
}
