namespace Hst.Amiga.Tests.PartitioningTests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FileSystems.FastFileSystem.Resizer;
using FileSystems.Pfs3.Resizer;
using FileSystems.SmartFileSystem.Resizer;
using RigidDiskBlocks;
using RigidDiskBlocks.Partitioning;
using Xunit;

public class GivenPartitionMinSize : PartitioningTestBase
{
    private static Task<PartitionMinSizeResult> GetMinSize(Stream stream, TestFileSystem fileSystem,
        int partitionNumber = TestPartitionNumber) => fileSystem switch
    {
        TestFileSystem.Pfs3 => Pfs3Resizer.GetMinSize(stream, partitionNumber),
        TestFileSystem.Sfs => SmartFileSystemResizer.GetMinSize(stream, partitionNumber),
        _ => FastFileSystemResizer.GetMinSize(stream, partitionNumber)
    };

    private static Task<PartitionOperationResult> Resize(Stream stream, TestFileSystem fileSystem,
        PartitionResizeOptions options) => fileSystem switch
    {
        TestFileSystem.Pfs3 => Pfs3Resizer.Resize(stream, TestPartitionNumber, options),
        TestFileSystem.Sfs => SmartFileSystemResizer.Resize(stream, TestPartitionNumber, options),
        _ => FastFileSystemResizer.Resize(stream, TestPartitionNumber, options)
    };

    /// <summary>
    /// Assert dry run fails for all sizes smaller than min size and partition can be shrunk to min size.
    /// </summary>
    private static async Task AssertMinSize(Stream stream, TestFileSystem fileSystem, PartitionMinSizeResult minSize,
        bool keepHighCyl = false)
    {
        Assert.True(minSize.Success, string.Join(Environment.NewLine, minSize.Errors));
        Assert.Empty(minSize.Messages);
        var partitionBlock = await ReadPartitionBlock(stream, TestPartitionNumber);
        Assert.InRange(minSize.MinCylinders, 1U, partitionBlock.HighCyl - partitionBlock.LowCyl);
        Assert.Equal(minSize.MinCylinders * PartitionGeometry.GetCylinderSize(partitionBlock), minSize.MinSize);

        PartitionResizeOptions CreateOptions(uint cylinders, bool dryRun) => new()
        {
            NewLowCyl = keepHighCyl ? partitionBlock.HighCyl - cylinders + 1 : partitionBlock.LowCyl,
            NewHighCyl = keepHighCyl ? partitionBlock.HighCyl : partitionBlock.LowCyl + cylinders - 1,
            DryRun = dryRun
        };

        for (var cylinders = 1U; cylinders < minSize.MinCylinders; cylinders++)
        {
            Assert.False((await Resize(stream, fileSystem, CreateOptions(cylinders, true))).Success,
                $"{cylinders} cylinders is possible, min is {minSize.MinCylinders}");
        }

        var expected = await Snapshot(stream, TestPartitionNumber);
        AssertSuccess(await Resize(stream, fileSystem, CreateOptions(minSize.MinCylinders, false)));
        AssertSnapshotsEqual(expected, await Snapshot(stream, TestPartitionNumber));
    }

    [Theory]
    [InlineData(TestFileSystem.Dos0)]
    [InlineData(TestFileSystem.Dos3)]
    [InlineData(TestFileSystem.Dos5)]
    [InlineData(TestFileSystem.Dos7)]
    [InlineData(TestFileSystem.Pfs3)]
    [InlineData(TestFileSystem.Sfs)]
    public async Task When_PartitionHasFiles_Then_PartitionCanBeShrunkToMinSizeAndNotSmaller(
        TestFileSystem fileSystem)
    {
        // arrange - disk with 3mb data in partition
        var stream = await CreateDisk(fileSystem);
        await WriteContent(stream, TestPartitionNumber, fileSystem, 10, 300 * 1024);

        // act - get min size
        var minSize = await GetMinSize(stream, fileSystem);

        // assert - min size is larger than files and is the smallest size possible
        Assert.True(minSize.MinSize > 3000 * 1024, $"Min size {minSize.MinSize}");
        await AssertMinSize(stream, fileSystem, minSize);
    }

    [Theory]
    [InlineData(TestFileSystem.Dos3, false)]
    [InlineData(TestFileSystem.Dos3, true)]
    [InlineData(TestFileSystem.Pfs3, false)]
    [InlineData(TestFileSystem.Pfs3, true)]
    [InlineData(TestFileSystem.Sfs, false)]
    [InlineData(TestFileSystem.Sfs, true)]
    public async Task When_PartitionHasDataAtEnd_Then_PartitionCanBeShrunkToMinSizeAndNotSmaller(
        TestFileSystem fileSystem, bool keepHighCyl)
    {
        // arrange - disk with data and administration blocks at end of partition
        var stream = await CreateDisk(fileSystem);
        await WriteContentAtEnd(stream, TestPartitionNumber, smallFiles: 1000);

        // act - get min size
        var minSize = await GetMinSize(stream, fileSystem);

        // assert - min size is the smallest size possible, when shrinking at end or start
        await AssertMinSize(stream, fileSystem, minSize, keepHighCyl);
    }

    [Theory]
    [InlineData(TestFileSystem.Dos3)]
    [InlineData(TestFileSystem.Pfs3)]
    [InlineData(TestFileSystem.Sfs)]
    public async Task When_PartitionIsEmpty_Then_PartitionCanBeShrunkToMinSizeAndNotSmaller(
        TestFileSystem fileSystem)
    {
        // arrange - disk with empty partition
        var stream = await CreateDisk(fileSystem);

        // act - get min size
        var minSize = await GetMinSize(stream, fileSystem);

        // assert - min size is the smallest size possible
        await AssertMinSize(stream, fileSystem, minSize);
    }

    [Theory]
    [InlineData(TestFileSystem.Dos3)]
    [InlineData(TestFileSystem.Pfs3)]
    [InlineData(TestFileSystem.Sfs)]
    public async Task When_GettingMinSize_Then_DiskIsNotChanged(TestFileSystem fileSystem)
    {
        // arrange - disk with data at end of partition
        var stream = await CreateDisk(fileSystem);
        await WriteContentAtEnd(stream, TestPartitionNumber, smallFiles: 300);
        var hash = await HashPartition(stream, TestPartitionNumber);

        // act - get min size twice
        var minSize1 = await GetMinSize(stream, fileSystem);
        var minSize2 = await GetMinSize(stream, fileSystem);

        // assert - min size is same and partition is not changed
        Assert.True(minSize1.Success);
        Assert.Equal(minSize1.MinCylinders, minSize2.MinCylinders);
        Assert.Equal(hash, await HashPartition(stream, TestPartitionNumber));
        Assert.Equal(49U, (await ReadPartitionBlock(stream, TestPartitionNumber)).HighCyl);
    }

    [Theory]
    [InlineData(TestFileSystem.Dos3)]
    [InlineData(TestFileSystem.Pfs3)]
    [InlineData(TestFileSystem.Sfs)]
    public async Task When_PartitionIsShrunkToMinSize_Then_MinSizeIsCurrentSize(TestFileSystem fileSystem)
    {
        // arrange - disk with partition shrunk to min size
        var stream = await CreateDisk(fileSystem);
        await WriteContent(stream, TestPartitionNumber, fileSystem, 10, 300 * 1024);
        var minCylinders = (await GetMinSize(stream, fileSystem)).MinCylinders;
        AssertSuccess(await Resize(stream, fileSystem,
            new PartitionResizeOptions { NewHighCyl = 30 + minCylinders - 1 }));

        // act - get min size
        var minSize = await GetMinSize(stream, fileSystem);

        // assert - min size is current size
        Assert.True(minSize.Success, string.Join(Environment.NewLine, minSize.Errors));
        Assert.Equal(minCylinders, minSize.MinCylinders);
    }

    [Theory]
    [InlineData(TestFileSystem.Dos3)]
    [InlineData(TestFileSystem.Pfs3)]
    [InlineData(TestFileSystem.Sfs)]
    public async Task When_FileSystemHasErrors_Then_ErrorIsReturned(TestFileSystem fileSystem)
    {
        // arrange - disk with partition overwritten with zeros
        var stream = await CreateDisk(fileSystem);
        var partitionBlock = await ReadPartitionBlock(stream, TestPartitionNumber);
        stream.Seek(PartitionGeometry.GetStartOffset(partitionBlock), SeekOrigin.Begin);
        await stream.WriteAsync(new byte[PartitionGeometry.GetSize(partitionBlock)]);

        // act - get min size
        var minSize = await GetMinSize(stream, fileSystem);

        // assert - error is returned
        Assert.False(minSize.Success);
        Assert.Contains(minSize.Errors, x => x.Contains("has errors before calculating min size"));
    }

    [Theory]
    [InlineData(TestFileSystem.Sfs, TestPartitionNumber, "is not Fast File System")]
    [InlineData(TestFileSystem.Dos3, 4, "not found")]
    public async Task When_PartitionHasOtherFileSystemOrDoesNotExist_Then_ErrorIsReturned(TestFileSystem fileSystem,
        int partitionNumber, string error)
    {
        // arrange - disk
        var stream = await CreateDisk(fileSystem);

        // act - get min size with fast file system resizer
        var minSize = await FastFileSystemResizer.GetMinSize(stream, partitionNumber);

        // assert - error is returned
        Assert.False(minSize.Success);
        Assert.Contains(error, minSize.Errors.Single());
    }
}
