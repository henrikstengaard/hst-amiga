namespace Hst.Amiga.RigidDiskBlocks.Partitioning
{
    /// <summary>
    /// Phase of moving or resizing a partition.
    /// </summary>
    public enum PartitionOperationPhase
    {
        /// <summary>
        /// File system is checked before the operation.
        /// </summary>
        CheckBefore,

        /// <summary>
        /// Partition data is moved to new location.
        /// </summary>
        MoveData,

        /// <summary>
        /// File system is resized. When shrinking, data in the area cut off is relocated.
        /// </summary>
        ResizeFileSystem,

        /// <summary>
        /// Rigid disk block and partition blocks are written.
        /// </summary>
        WriteRigidDiskBlock,

        /// <summary>
        /// File system is checked after the operation.
        /// </summary>
        CheckAfter
    }
}
