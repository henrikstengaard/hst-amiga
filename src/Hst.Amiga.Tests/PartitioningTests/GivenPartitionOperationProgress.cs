namespace Hst.Amiga.Tests.PartitioningTests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FileSystems.FastFileSystem.Mover;
using FileSystems.FastFileSystem.Resizer;
using FileSystems.Pfs3.Mover;
using FileSystems.Pfs3.Resizer;
using FileSystems.SmartFileSystem.Mover;
using FileSystems.SmartFileSystem.Resizer;
using RigidDiskBlocks.Partitioning;
using Xunit;

public class GivenPartitionOperationProgress : PartitioningTestBase
{
    private class CollectingProgress : IProgress<PartitionOperationProgress>
    {
        public List<PartitionOperationProgress> Reports { get; } = new();

        /// <summary>
        /// Phases in the order reported without repeated reports of same phase.
        /// </summary>
        public IEnumerable<PartitionOperationPhase> Phases =>
            Reports.Select(x => x.Phase).Where((x, i) => i == 0 || Reports[i - 1].Phase != x);

        public void Report(PartitionOperationProgress value) => Reports.Add(value);
    }

    private static Task<PartitionOperationResult> Move(Stream stream, TestFileSystem fileSystem,
        PartitionMoveOptions options) => fileSystem switch
    {
        TestFileSystem.Pfs3 => Pfs3Mover.Move(stream, TestPartitionNumber, options),
        TestFileSystem.Sfs => SmartFileSystemMover.Move(stream, TestPartitionNumber, options),
        _ => FastFileSystemMover.Move(stream, TestPartitionNumber, options)
    };

    private static Task<PartitionOperationResult> Resize(Stream stream, TestFileSystem fileSystem,
        PartitionResizeOptions options) => fileSystem switch
    {
        TestFileSystem.Pfs3 => Pfs3Resizer.Resize(stream, TestPartitionNumber, options),
        TestFileSystem.Sfs => SmartFileSystemResizer.Resize(stream, TestPartitionNumber, options),
        _ => FastFileSystemResizer.Resize(stream, TestPartitionNumber, options)
    };

    /// <summary>
    /// Fast file system places data after root block in the middle of partition, other file systems place data from
    /// the start of partition.
    /// </summary>
    private static async Task<Stream> CreateDiskWithDataInSecondHalf(TestFileSystem fileSystem)
    {
        var stream = await CreateDisk(fileSystem);
        if (fileSystem is TestFileSystem.Pfs3 or TestFileSystem.Sfs)
        {
            await WriteContentAtEnd(stream, TestPartitionNumber, smallFiles: 300);
        }
        else
        {
            await WriteContent(stream, TestPartitionNumber, fileSystem);
        }

        return stream;
    }

    /// <summary>
    /// Assert bytes are reported from 0 to total, are increasing and not reported more than once per mb.
    /// </summary>
    private static void AssertBytesReported(CollectingProgress progress, PartitionOperationPhase phase, long total)
    {
        var reports = progress.Reports.Where(x => x.Phase == phase && x.BytesTotal > 0).ToList();
        Assert.NotEmpty(reports);
        Assert.All(reports, x => Assert.Equal(total, x.BytesTotal));
        Assert.Equal(0, reports[0].BytesProcessed);
        Assert.Equal(total, reports[^1].BytesProcessed);
        for (var i = 1; i < reports.Count; i++)
        {
            Assert.True(reports[i].BytesProcessed > reports[i - 1].BytesProcessed);
        }

        Assert.True(reports.Count <= total / (1024 * 1024) + 2, $"{reports.Count} reports");
    }

    [Theory]
    [InlineData(TestFileSystem.Dos3, 33U)]
    [InlineData(TestFileSystem.Pfs3, 26U)]
    [InlineData(TestFileSystem.Sfs, 85U)]
    public async Task When_MovingPartition_Then_PhasesAndBytesMovedAreReported(TestFileSystem fileSystem,
        uint newLowCyl)
    {
        // arrange - disk
        var stream = await CreateDisk(fileSystem);
        var size = PartitionGeometry.GetSize(await ReadPartitionBlock(stream, TestPartitionNumber));
        var progress = new CollectingProgress();

        // act - move partition
        var result = await Move(stream, fileSystem,
            new PartitionMoveOptions { NewLowCyl = newLowCyl, Progress = progress });

        // assert - phases and bytes are reported
        AssertSuccess(result);
        Assert.Equal(new[]
        {
            PartitionOperationPhase.CheckBefore, PartitionOperationPhase.MoveData,
            PartitionOperationPhase.WriteRigidDiskBlock, PartitionOperationPhase.CheckAfter
        }, progress.Phases);
        AssertBytesReported(progress, PartitionOperationPhase.MoveData, size);
    }

    [Theory]
    [InlineData(TestFileSystem.Dos3)]
    [InlineData(TestFileSystem.Pfs3)]
    [InlineData(TestFileSystem.Sfs)]
    public async Task When_ShrinkingAndMovingPartition_Then_BytesRelocatedAndMovedAreReported(
        TestFileSystem fileSystem)
    {
        // arrange - disk with data in second half of partition
        var stream = await CreateDiskWithDataInSecondHalf(fileSystem);
        var expected = await Snapshot(stream, TestPartitionNumber);
        var progress = new CollectingProgress();

        // act - shrink partition to half the size and move it to the end
        var result = await Resize(stream, fileSystem,
            new PartitionResizeOptions { NewLowCyl = 40, NewHighCyl = 49, Progress = progress });

        // assert - phases are reported in order
        AssertSuccess(result);
        Assert.Equal(new[]
        {
            PartitionOperationPhase.CheckBefore, PartitionOperationPhase.ResizeFileSystem,
            PartitionOperationPhase.MoveData, PartitionOperationPhase.WriteRigidDiskBlock,
            PartitionOperationPhase.CheckAfter
        }, progress.Phases);

        // assert - bytes relocated include a file of at least 100kb and bytes moved are size of shrunk partition
        var relocated = progress.Reports.Last(x => x.Phase == PartitionOperationPhase.ResizeFileSystem).BytesTotal;
        Assert.True(relocated >= 100 * 1024, $"{relocated} bytes relocated");
        AssertBytesReported(progress, PartitionOperationPhase.ResizeFileSystem, relocated);
        AssertBytesReported(progress, PartitionOperationPhase.MoveData,
            PartitionGeometry.GetSize(await ReadPartitionBlock(stream, TestPartitionNumber)));
        AssertSnapshotsEqual(expected, await Snapshot(stream, TestPartitionNumber));
    }

    [Theory]
    [InlineData(TestFileSystem.Dos3)]
    [InlineData(TestFileSystem.Pfs3)]
    [InlineData(TestFileSystem.Sfs)]
    public async Task When_ResizingPartitionWithDryRun_Then_OnlyCheckAndResizePhasesAreReported(
        TestFileSystem fileSystem)
    {
        // arrange - disk with data in second half of partition
        var stream = await CreateDiskWithDataInSecondHalf(fileSystem);
        var progress = new CollectingProgress();

        // act - shrink partition with dry run
        var result = await Resize(stream, fileSystem,
            new PartitionResizeOptions { NewLowCyl = 40, NewHighCyl = 49, DryRun = true, Progress = progress });

        // assert - no bytes are reported
        AssertSuccess(result);
        Assert.Equal(new[] { PartitionOperationPhase.CheckBefore, PartitionOperationPhase.ResizeFileSystem },
            progress.Phases);
        Assert.All(progress.Reports, x => Assert.Equal(0, x.BytesTotal));
    }
}
