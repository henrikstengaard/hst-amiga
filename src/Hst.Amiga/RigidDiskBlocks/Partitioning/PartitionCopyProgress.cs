namespace Hst.Amiga.RigidDiskBlocks.Partitioning
{
    using System;

    /// <summary>
    /// Reports bytes copied in a phase as partition operation progress. Reports are limited to one per interval
    /// bytes, so copying many small pieces doesn't flood the receiver. The start and the end are always reported.
    /// </summary>
    internal class PartitionCopyProgress : IProgress<long>
    {
        private const long Interval = 1024 * 1024;

        private readonly IProgress<PartitionOperationProgress> progress;
        private readonly PartitionOperationPhase phase;
        private readonly long bytesTotal;
        private long bytesProcessed;
        private long bytesReported;

        public PartitionCopyProgress(IProgress<PartitionOperationProgress> progress, PartitionOperationPhase phase,
            long bytesTotal)
        {
            this.progress = progress;
            this.phase = phase;
            this.bytesTotal = bytesTotal;

            if (bytesTotal > 0)
            {
                progress?.Report(new PartitionOperationProgress(phase, 0, bytesTotal));
            }
        }

        /// <summary>
        /// Add bytes copied since last call.
        /// </summary>
        public void Add(long bytes) => Report(bytesProcessed + bytes);

        /// <summary>
        /// Report total number of bytes copied so far.
        /// </summary>
        public void Report(long value)
        {
            bytesProcessed = value;
            if (bytesProcessed - bytesReported < Interval && bytesProcessed < bytesTotal)
            {
                return;
            }

            bytesReported = bytesProcessed;
            progress?.Report(new PartitionOperationProgress(phase, bytesProcessed, bytesTotal));
        }
    }
}
