namespace Hst.Amiga.Tests.SmartFileSystemTests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FileSystems;
using FileSystems.Exceptions;
using FileSystems.FastFileSystem;
using FileSystems.SmartFileSystem;
using FileSystems.SmartFileSystem.Blocks;
using RigidDiskBlocks;
using Xunit;
using FileMode = FileSystems.FileMode;
using Volume = FileSystems.SmartFileSystem.Volume;

/// <summary>
/// Tests metadata blocks cached and written as a transaction, when volume is flushed.
/// </summary>
public class GivenSmartFileSystemVolumeWithCachedBlocks : SmartFileSystemTestBase
{
    [Theory]
    [InlineData(512)]
    [InlineData(1024)]
    [InlineData(32768)]
    public void When_BuildingOperations_Then_ParsedAndUncompressedBlocksAreSame(int blockSize)
    {
        // arrange - empty, filled, random and sparse blocks
        var random = new Random(1);
        var filled = Enumerable.Repeat((byte)0xff, blockSize).ToArray();
        var randomBytes = new byte[blockSize];
        random.NextBytes(randomBytes);
        var sparse = new byte[blockSize];
        for (var i = 0; i < blockSize / 40; i++)
        {
            sparse[random.Next(blockSize)] = (byte)random.Next(256);
        }

        var blocks = new[] { (1U, new byte[blockSize]), (0x12345678U, filled), (300U, randomBytes), (70000U, sparse) };

        // act
        var operations = Transactions.ParseOperations(Transactions.BuildOperations(blocks));

        // assert
        Assert.Equal(blocks.Select(x => x.Item1), operations.Select(x => x.Block));
        for (var i = 0; i < blocks.Length; i++)
        {
            Assert.Equal(1, operations[i].Bits);
            var blockBytes = new byte[blockSize];
            Transactions.Uncompress(blockBytes, operations[i].Data);
            Assert.Equal(blocks[i].Item2, blockBytes);
        }
    }

    [Theory]
    [InlineData(1, 20, 1024, 512)]
    [InlineData(2, 20, 5, 512)]
    [InlineData(3, 1, 5, 512)]
    [InlineData(4, 0, 1024, 512)]
    [InlineData(5, 0, 5, 1024)]
    public async Task When_ChangingVolumeRandomly_Then_RemountedVolumeIsValidWithSameFiles(int seed,
        int operationsPerFlush, int cachedBlocks, int blockSize)
    {
        // arrange
        var random = new Random(seed);
        var stream = await CreateSmartFileSystemFormattedDisk(12 * 1024 * 1024, blockSize);
        var model = new Dictionary<string, byte[]>();

        // act
        await using (var volume = await MountVolume(stream))
        {
            volume.Volume.BlockCache = new BlockCache(cachedBlocks);
            await CreateDirectories(volume);
            for (var i = 0; i < 2500; i++)
            {
                await ChangeRandomly(volume, model, random);
                if (operationsPerFlush > 0 && i % operationsPerFlush == 0)
                {
                    await volume.Flush();
                }
            }

            // assert - files are same before remounting
            Assert.Empty(await FindDifferences(volume, model));
        }

        // assert
        await AssertVolumeIsValid(stream);
        await using (var volume = await MountVolume(stream))
        {
            Assert.Empty(await FindDifferences(volume, model));
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 7)]
    [InlineData(3, 40)]
    [InlineData(4, 1000)]
    public async Task When_WritingIsInterrupted_Then_RemountedVolumeIsValidAndFilesAreIntact(int seed,
        int operationsPerFlush)
    {
        // arrange - small disk with little free space, so blocks of deleted files are reused
        var random = new Random(seed);
        var formatted = await CreateSmartFileSystemFormattedDisk(3 * 1024 * 1024);
        await using (var volume = await MountVolume(formatted))
        {
            await CreateDirectories(volume);
            await WriteFile(volume, "filler", new byte[volume.Free - 500 * 1024]);
        }

        var diskBytes = new byte[formatted.Length];
        formatted.Position = 0;
        await formatted.ReadExactlyAsync(diskBytes);
        var partitionBlock = await ReadPartitionBlock(formatted);

        // record writes and all versions of files between each flush, where null is file not existing
        var model = new Dictionary<string, byte[]>();
        var recorder = new RecordingStream((byte[])diskBytes.Clone());
        var versions = new Dictionary<string, List<byte[]>>();
        var flushes = new List<(int Writes, Dictionary<string, List<byte[]>> Versions)>();
        await using (var volume = await SmartFileSystemVolume.Mount(recorder, partitionBlock))
        {
            for (var i = 1; i <= 200; i++)
            {
                try
                {
                    await ChangeRandomly(volume, model, random, 12);
                }
                catch (DiskFullException)
                {
                    Assert.Fail("Disk must not be full in this test");
                }

                foreach (var path in versions.Keys.Union(model.Keys).ToList())
                {
                    if (!versions.TryGetValue(path, out var fileVersions))
                    {
                        versions[path] = fileVersions = new List<byte[]> { null };
                    }

                    var current = model.GetValueOrDefault(path);
                    if (!ReferenceEquals(fileVersions.Last(), current))
                    {
                        fileVersions.Add(current);
                    }
                }

                if (i % operationsPerFlush == 0)
                {
                    await volume.Flush();
                    flushes.Add((recorder.Writes.Count, versions));
                    versions = model.ToDictionary(x => x.Key, x => new List<byte[]> { x.Value });
                }
            }
        }

        flushes.Add((recorder.Writes.Count, versions));

        // act - interrupt after each write and in the middle of it
        var replayed = 0;
        var flush = 0;
        for (var i = 0; i < recorder.Writes.Count; i++)
        {
            var write = recorder.Writes[i];
            while (flushes[flush].Writes <= i)
            {
                flush++;
            }

            var sectors = write.Bytes.Length / 512;
            foreach (var sectorsWritten in new[] { 0, sectors / 2 }.Distinct())
            {
                var interrupted = (byte[])diskBytes.Clone();
                Array.Copy(write.Bytes, 0, interrupted, write.Offset, sectorsWritten * 512);
                using var stream = new MemoryStream(interrupted);

                // assert - mounted volume is valid
                var mounted = await SmartFileSystemHelper.Mount(stream, partitionBlock);
                replayed += mounted.Logs.Any(x => x.Contains("reapplied")) ? 1 : 0;
                Assert.DoesNotContain(mounted.Logs, x => x.StartsWith("WARNING"));
                Assert.Empty(await SmartFileSystemVerifier.Verify(mounted, partitionBlock.PreAlloc));

                // assert - files have data of one of their versions
                await using var volume = await SmartFileSystemVolume.Mount(stream, partitionBlock);
                Assert.Empty(await FindDamagedFiles(volume, flushes[flush].Versions));
            }

            Array.Copy(write.Bytes, 0, diskBytes, write.Offset, write.Bytes.Length);
        }

        // assert - interrupted transactions were reapplied
        Assert.True(replayed > 5, $"{replayed} transactions reapplied");
    }

    [Fact]
    public async Task When_CreatingManyFilesWithoutFlushing_Then_ChangedBlocksAreLimited()
    {
        // arrange
        var stream = await CreateSmartFileSystemFormattedDisk();
        await using var volume = await MountVolume(stream);

        // act & assert
        for (var i = 0; i < 5000; i++)
        {
            await volume.CreateFile($"file{i}");
            Assert.InRange(volume.Volume.BlockCache.DirtyCount, 0, Volume.MaxDirtyBlocks);
            Assert.InRange(volume.Volume.BlockCache.Count, 0, Volume.BlockCacheSize);
        }
    }

    [Fact]
    public async Task When_ReadingFilesInManyDirectories_Then_BlocksAreReadFromCache()
    {
        // arrange
        var stream = await CreateSmartFileSystemFormattedDisk();
        await using (var volume = await MountVolume(stream))
        {
            for (var i = 0; i < 200; i++)
            {
                await volume.ChangeDirectory("/");
                await volume.CreateDirectory($"dir{i}");
                await volume.ChangeDirectory($"dir{i}");
                await WriteFile(volume, "file", CreateTestData(20000, i));
            }
        }

        // act
        var countingStream = new CountingStream(stream);
        await using (var volume = await MountVolume(countingStream))
        {
            countingStream.Reset();
            for (var i = 0; i < 200; i++)
            {
                await volume.ChangeDirectory($"/dir{i}");
                Assert.Equal(CreateTestData(20000, i), await ReadFile(volume, "file"));
            }
        }

        // assert - few reads for each file of 40 blocks
        Assert.InRange(countingStream.Reads, 200, 1600);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task When_FindingFreeBlocks_Then_ResultIsSameAsCheckingEachBlock(int seed)
    {
        // arrange - bitmap with random runs of free and used blocks
        var random = new Random(seed);
        var stream = await CreateSmartFileSystemFormattedDisk(6 * 1024 * 1024);
        var volume = await SmartFileSystemHelper.Mount(stream, await ReadPartitionBlock(stream));
        var total = volume.TotalBlocks;
        var isFree = new bool[total];
        uint block = 0;
        while (block < total)
        {
            var free = random.Next(2) == 0;
            for (var length = random.Next(1, free ? 60 : 400); length > 0 && block < total; length--, block++)
            {
                isFree[block] = free;
                var bit = (int)(block % volume.BlocksInBitmap);
                var map = volume.BitmapBlocks[block / volume.BlocksInBitmap].Map;
                map[bit >> 5] = free ? map[bit >> 5] | 0x80000000U >> (bit & 31) : map[bit >> 5] & ~(0x80000000U >> (bit & 31));
            }
        }

        for (var i = 0; i < 300; i++)
        {
            var start = (uint)random.Next((int)total);
            var count = random.Next(1, 60);

            // act
            var space = FileSystems.SmartFileSystem.Bitmap.FindSpace(volume, (uint)count, start, total);
            var run = FileSystems.SmartFileSystem.Bitmap.FindRun(volume, start, (uint)count);

            // assert
            var expectedSpace = Enumerable.Range((int)start, (int)(total - start))
                .Where(x => x + count <= total && Enumerable.Range(x, count).All(y => isFree[y]))
                .Select(x => (uint?)x).FirstOrDefault();
            Assert.Equal(expectedSpace, space);

            var expectedStart = Enumerable.Range(0, (int)total).Select(x => (uint)((start + x) % total))
                .First(x => isFree[x]);
            uint expectedLength = 0;
            while (expectedLength < count && expectedStart + expectedLength < total &&
                   isFree[expectedStart + expectedLength])
            {
                expectedLength++;
            }

            Assert.Equal((expectedStart, expectedLength), run);
        }
    }

    [Fact]
    public async Task When_DiskIsFull_Then_ChangesAreWrittenWithoutTransaction()
    {
        // arrange - fill disk
        var stream = await CreateSmartFileSystemFormattedDisk(6 * 1024 * 1024);
        byte[] data;
        await using (var volume = await MountVolume(stream))
        {
            await volume.CreateFile("small");
            await volume.CreateFile("large");
            data = CreateTestData((int)volume.Free);
            await WriteFile(volume, "large", data);
            Assert.Equal(0, volume.Free);
            await volume.Flush();

            // act
            await volume.SetComment("small", "comment");
            await volume.SetDate("large", new DateTime(2020, 1, 2));
        }

        // assert
        await AssertVolumeIsValid(stream);
        await using (var volume = await MountVolume(stream))
        {
            Assert.Equal("comment", (await volume.FindEntry("small")).Entry.Comment);
            Assert.Equal(data, await ReadFile(volume, "large"));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task When_FillingFragmentedDiskRepeatedly_Then_VolumeIsValid(int seed)
    {
        // arrange
        var random = new Random(seed);
        var stream = await CreateSmartFileSystemFormattedDisk(6 * 1024 * 1024);
        var model = new Dictionary<string, byte[]>();
        var diskFull = 0;

        // act - write files until disk is full and then delete some of them
        await using (var volume = await MountVolume(stream))
        {
            await CreateDirectories(volume);
            for (var i = 0; i < 4000; i++)
            {
                var path = $"/dir{random.Next(4)}/file{i}";
                var data = new byte[random.Next(random.Next(10) == 0 ? 200000 : 2000)];
                random.NextBytes(data);
                try
                {
                    await volume.ChangeDirectory(path[..5]);
                    await WriteFile(volume, path.Split('/').Last(), data);
                    model[path] = data;
                }
                catch (DiskFullException)
                {
                    diskFull++;
                    if ((await volume.FindEntry(path.Split('/').Last())).Entry != null)
                    {
                        await volume.Delete(path.Split('/').Last());
                    }

                    foreach (var deleted in model.Keys.Where(_ => random.Next(3) == 0).ToList())
                    {
                        await volume.ChangeDirectory("/");
                        await volume.Delete(deleted);
                        model.Remove(deleted);
                    }
                }
            }

            Assert.Empty(await FindDifferences(volume, model));
        }

        // assert
        Assert.True(diskFull > 5, $"Disk was full {diskFull} times");
        await AssertVolumeIsValid(stream);
        await using (var volume = await MountVolume(stream))
        {
            Assert.Empty(await FindDifferences(volume, model));
        }
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public async Task When_ReadingAndWritingAtRandomPositions_Then_DataIsSame(int blockSize)
    {
        // arrange - two files written alternately, so they have many extents
        var random = new Random(1);
        var stream = await CreateSmartFileSystemFormattedDisk(fileSystemBlockSize: blockSize);
        var expected = new[] { new byte[500000], new byte[500000] };
        await using (var volume = await MountVolume(stream))
        {
            await using var file0 = await volume.OpenFile("file0", FileMode.Write);
            await using var file1 = await volume.OpenFile("file1", FileMode.Write);
            var files = new[] { file0, file1 };
            for (var position = 0; position < 500000; position += 20000)
            {
                for (var i = 0; i < 2; i++)
                {
                    random.NextBytes(expected[i].AsSpan(position, 20000));
                    await files[i].WriteAsync(expected[i], position, 20000);
                }
            }

            // act
            for (var i = 0; i < 500; i++)
            {
                var file = random.Next(2);
                var position = random.Next(500000);
                var count = random.Next(1, Math.Min(60000, 500000 - position) + 1);
                files[file].Position = position;
                if (random.Next(2) == 0)
                {
                    random.NextBytes(expected[file].AsSpan(position, count));
                    await files[file].WriteAsync(expected[file], position, count);
                }
                else
                {
                    var buffer = new byte[count + 2];
                    Assert.Equal(count, await files[file].ReadAsync(buffer, 1, count));
                    Assert.True(buffer.AsSpan(1, count).SequenceEqual(expected[file].AsSpan(position, count)));
                    Assert.Equal(0, buffer[0]);
                    Assert.Equal(0, buffer[count + 1]);
                }
            }
        }

        // assert
        await AssertVolumeIsValid(stream);
        await using (var volume = await MountVolume(stream))
        {
            Assert.Equal(expected[0], await ReadFile(volume, "file0"));
            Assert.Equal(expected[1], await ReadFile(volume, "file1"));
        }
    }

    private static async Task CreateDirectories(SmartFileSystemVolume volume)
    {
        for (var i = 0; i < 4; i++)
        {
            await volume.CreateDirectory($"dir{i}");
        }
    }

    /// <summary>
    /// Create, overwrite, append to, delete, rename or set comment of a random file. Data arrays in model are replaced
    /// and not changed.
    /// </summary>
    private static async Task ChangeRandomly(SmartFileSystemVolume volume, Dictionary<string, byte[]> model,
        Random random, int files = 40)
    {
        var path = $"/dir{random.Next(4)}/file{random.Next(files)}";
        var name = path.Split('/').Last();
        await volume.ChangeDirectory(path[..5]);
        var exists = model.TryGetValue(path, out var existing);

        switch (random.Next(8))
        {
            case 0 when exists:
                await volume.Delete(name);
                model.Remove(path);
                break;
            case 1 when exists:
                var newPath = $"/dir{random.Next(4)}/file{random.Next(files)}";
                if (model.ContainsKey(newPath))
                {
                    break;
                }

                await volume.Rename(name, newPath);
                model.Remove(path);
                model[newPath] = existing;
                break;
            case 2 when exists:
                await volume.SetComment(name, new string('c', random.Next(80)));
                break;
            case 3 when exists:
                var appended = new byte[random.Next(1, 3000)];
                random.NextBytes(appended);
                await using (var file = await volume.OpenFile(name, FileMode.Append))
                {
                    await file.WriteAsync(appended, 0, appended.Length);
                }

                model[path] = existing.Concat(appended).ToArray();
                break;
            default:
                var data = new byte[random.Next(4) == 0 ? random.Next(40000) : random.Next(3000)];
                random.NextBytes(data);
                await using (var file = await volume.OpenFile(name, FileMode.Write, true))
                {
                    // write in parts, so blocks are allocated while file has data
                    var firstPart = random.Next(data.Length + 1);
                    await file.WriteAsync(data, 0, firstPart);
                    await file.WriteAsync(data, firstPart, data.Length - firstPart);
                }

                model[path] = data;
                break;
        }
    }

    private static async Task<IList<string>> FindDifferences(SmartFileSystemVolume volume,
        Dictionary<string, byte[]> model)
    {
        var differences = new List<string>();
        foreach (var file in model)
        {
            await volume.ChangeDirectory(file.Key[..5]);
            var name = file.Key.Split('/').Last();
            if ((await volume.FindEntry(name)).Entry == null)
            {
                differences.Add($"{file.Key} not found");
            }
            else if (!(await ReadFile(volume, name)).AsSpan().SequenceEqual(file.Value))
            {
                differences.Add($"{file.Key} has other data");
            }
        }

        return differences;
    }

    /// <summary>
    /// Find files, which don't have data of one of the versions. A file can have the first part of a version, if volume
    /// was flushed while writing it.
    /// </summary>
    private static async Task<IList<string>> FindDamagedFiles(SmartFileSystemVolume volume,
        Dictionary<string, List<byte[]>> versions)
    {
        var damaged = new List<string>();
        foreach (var file in versions)
        {
            await volume.ChangeDirectory(file.Key[..5]);
            var name = file.Key.Split('/').Last();
            var data = (await volume.FindEntry(name)).Entry == null ? null : await ReadFile(volume, name);

            // a file not found is only valid, if it was deleted, renamed or not created yet. Files unchanged must be same
            var isValid = file.Value.Count == 1
                ? data != null && data.AsSpan().SequenceEqual(file.Value[0])
                : data == null
                    ? file.Value.Contains(null)
                    : file.Value.Any(x => x != null && x.AsSpan().StartsWith(data));
            if (!isValid)
            {
                damaged.Add($"{file.Key}, {(data == null ? "not found" : $"{data.Length} bytes")}");
            }
        }

        return damaged;
    }

    /// <summary>
    /// Memory stream recording writes.
    /// </summary>
    private class RecordingStream : MemoryStream
    {
        public List<(int Offset, byte[] Bytes)> Writes { get; } = new();

        public RecordingStream(byte[] bytes) : base(bytes)
        {
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes.Add(((int)Position, buffer.AsSpan(offset, count).ToArray()));
            base.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count,
            System.Threading.CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }
    }
}
