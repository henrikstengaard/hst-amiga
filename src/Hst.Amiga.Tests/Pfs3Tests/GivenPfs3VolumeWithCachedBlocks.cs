namespace Hst.Amiga.Tests.Pfs3Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FileSystems;
using FileSystems.Pfs3;
using FileSystems.Pfs3.Doctor;
using RigidDiskBlocks;
using Xunit;
using FileMode = FileSystems.FileMode;

/// <summary>
/// Blocks are kept in cache, when volume is flushed. These tests check that cached blocks match blocks on disk.
/// </summary>
[Trait("Category", "PFS3")]
public class GivenPfs3VolumeWithCachedBlocks : Pfs3TestBase
{
    [Theory]
    [InlineData(1, 30, 2400)]
    [InlineData(2, 30, 10)]
    [InlineData(3, 1, 2400)]
    [InlineData(4, 1, 10)]
    [InlineData(5, 0, 10)]
    public async Task When_ChangingVolumeRandomlyWithFlushes_Then_RemountedVolumeHasSameEntriesAndNoErrors(int seed,
        int operationsPerFlush, int cachedBlocks)
    {
        // arrange - formatted disk and model of expected files by directory
        var stream = await CreatePfs3FormattedDisk();
        var random = new Random(seed);
        var model = new Dictionary<string, Dictionary<string, (byte[] Data, string Comment)>>
        {
            { string.Empty, new Dictionary<string, (byte[], string)>() }
        };
        var number = 0;

        // act - change volume randomly
        await using (var volume = await MountVolume(stream))
        {
            volume.g.glob_lrudata.poolsize = (uint)cachedBlocks;
            for (var i = 0; i < 3000; i++)
            {
                var directory = model.Keys.ElementAt(random.Next(model.Count));
                var files = model[directory];
                await volume.ChangeDirectory("/" + directory);
                var file = files.Count == 0 ? null : files.Keys.ElementAt(random.Next(files.Count));

                // phases growing and shrinking volume, so dir blocks and anode blocks are emptied and reused
                var operation = random.Next(100) + (i / 500 % 2 == 0 ? 0 : 35);
                if (operation < 3 && model.Count < 20)
                {
                    var name = $"dir{number++}";
                    await volume.ChangeDirectory("/");
                    await volume.CreateDirectory(name);
                    model.Add(name, new Dictionary<string, (byte[], string)>());
                }
                else if (operation < 55 || file == null)
                {
                    // long names fill dir blocks faster
                    var name = $"file{number++}-{new string('x', random.Next(60))}";
                    files[name] = (await WriteFile(volume, name, random), string.Empty);
                }
                else if (operation < 65)
                {
                    files[file] = (await WriteFile(volume, file, random), files[file].Comment);
                }
                else if (operation < 75)
                {
                    var comment = new string('c', random.Next(1, 79));
                    await volume.SetComment(file, comment);
                    files[file] = (files[file].Data, comment);
                }
                else if (operation < 85)
                {
                    var name = $"renamed{number++}";
                    await volume.Rename(file, name);
                    files.Remove(file, out var value);
                    files.Add(name, value);
                }
                else if (operation == 134 && directory.Length > 0)
                {
                    foreach (var name in files.Keys)
                    {
                        await volume.Delete(name);
                    }

                    await volume.ChangeDirectory("/");
                    await volume.Delete(directory);
                    model.Remove(directory);
                }
                else
                {
                    await volume.Delete(file);
                    files.Remove(file);
                }

                if (operationsPerFlush > 0 && i % operationsPerFlush == 0)
                {
                    await volume.Flush();
                }
            }

            // assert - mounted volume matches model
            await AssertVolume(volume, model);
        }

        // assert - remounted volume matches model
        await using (var volume = await MountVolume(stream))
        {
            await AssertVolume(volume, model);
        }

        // assert - doctor finds no errors
        var rigidDiskBlock = await RigidDiskBlockReader.Read(stream);
        var messages = new List<string>();
        var doctorVolume = Pfs3Doctor.OpenVolume(stream, rigidDiskBlock.PartitionBlocks.First());
        doctorVolume.ShowMsg = messages.Add;
        var doctor = await Pfs3Doctor.Run(doctorVolume, Mode.Check);
        Assert.True(doctor.Result == Error.None && doctor.Stats.NumErrors == 0, string.Join("\n", messages));
    }

    [Fact]
    public async Task When_LookingUpFilesInLargeDirectoryAfterFlush_Then_BlocksAreReadFromCache()
    {
        // arrange - directory with more blocks than fits in number of buffers for partition
        var stream = await CreatePfs3FormattedDisk();
        var countingStream = new CountingStream(stream);
        await using var volume = await MountVolume(countingStream);
        for (var i = 0; i < 2000; i++)
        {
            await volume.CreateFile($"file{i}");
        }

        await volume.Flush();
        await volume.ListEntries();
        var reads = countingStream.Reads;

        // act - look up files and flush changes
        for (var i = 0; i < 2000; i += 100)
        {
            var result = await volume.FindEntry($"FILE{i}");
            Assert.Equal($"file{i}", result.Entry.Name);
            await volume.SetComment($"file{i}", "comment");
            await volume.Flush();
        }

        // assert - no blocks are read
        Assert.Equal(reads, countingStream.Reads);
    }

    [Fact]
    public async Task When_FlushingVolumeRepeatedly_Then_LockedBlocksAreReleasedAndCacheIsLimited()
    {
        // arrange - cache limited to fewer blocks than directory has
        var stream = await CreatePfs3FormattedDisk();
        await using var volume = await MountVolume(stream);
        volume.g.glob_lrudata.poolsize = 30;

        // act - create files flushing volume
        for (var i = 0; i < 3000; i++)
        {
            await volume.CreateFile($"file{i}-{new string('x', 60)}");
            if (i % 20 == 0)
            {
                await volume.Flush();
            }
        }

        // assert - directory has more blocks than cached. cache can exceed its size with blocks locked between flushes
        Assert.Equal(3000, (await volume.ListEntries()).Count());
        Assert.InRange(volume.g.glob_lrudata.LRUqueue.Count + volume.g.glob_lrudata.LRUpool.Count, 1, 60);
    }

    [Fact]
    public async Task When_FlushingVolumeWithFileOpenForWriting_Then_FileIsWritten()
    {
        // arrange - cache of few blocks, so blocks not locked are reused
        var stream = await CreatePfs3FormattedDisk();
        var data = new byte[200000];
        new Random(1).NextBytes(data);
        await using (var volume = await MountVolume(stream))
        {
            volume.g.glob_lrudata.poolsize = 10;

            // act - flush volume and create files in other directories, while file is open
            // file is in a directory not used by other operations, so nothing else keeps its dir block in cache
            await volume.CreateDirectory("opendir");
            await volume.ChangeDirectory("opendir");
            await using (var file = await volume.OpenFile("open", FileMode.Write, true))
            {
                await file.WriteAsync(data, 0, data.Length / 2);
                await volume.Flush();
                for (var i = 0; i < 30; i++)
                {
                    await volume.ChangeDirectory("/");
                    await volume.CreateDirectory($"dir{i}");
                    await volume.ChangeDirectory($"dir{i}");
                    await volume.CreateFile("file");
                    await volume.Flush();
                }

                await file.WriteAsync(data, data.Length / 2, data.Length / 2);
            }
        }

        // assert - remounted volume has data written
        await using (var volume = await MountVolume(stream))
        {
            await volume.ChangeDirectory("opendir");
            await using var file = await volume.OpenFile("open", FileMode.Read);
            using var content = new MemoryStream();
            await file.CopyToAsync(content);
            Assert.Equal(data, content.ToArray());
        }
    }

    [Fact]
    public async Task When_ReadingManyDirectoriesWithoutFlushing_Then_CacheIsLimited()
    {
        // arrange - more directories than blocks cached
        var stream = await CreatePfs3FormattedDisk();
        await using (var volume = await MountVolume(stream))
        {
            for (var i = 0; i < 300; i++)
            {
                await volume.ChangeDirectory("/");
                await volume.CreateDirectory($"dir{i}");
                await volume.ChangeDirectory($"dir{i}");
                await volume.CreateFile("file");
            }
        }

        // act - look up and read a file in each directory like copying from volume does
        var countingStream = new CountingStream(stream);
        await using (var volume = await MountVolume(countingStream))
        {
            volume.g.glob_lrudata.poolsize = 50;
            for (var i = 0; i < 300; i++)
            {
                await volume.ChangeDirectory($"/dir{i}");
                Assert.NotNull((await volume.FindEntry("file")).Entry);
                await using var file = await volume.OpenFile("file", FileMode.Read);
            }

            // assert - cache isn't filled with locked blocks and index blocks are kept in cache
            Assert.InRange(volume.g.glob_lrudata.LRUqueue.Count + volume.g.glob_lrudata.LRUpool.Count, 1, 60);
            Assert.InRange(countingStream.Reads, 300, 600);
        }
    }

    [Fact]
    public async Task When_SettingDateAndFlushing_Then_CachedDateIsSameAsRemountedVolume()
    {
        // arrange - date more precise than 1/50 second
        var stream = await CreatePfs3FormattedDisk();
        var date = new DateTime(2024, 5, 6, 7, 8, 9).AddTicks(1234567);
        DateTime? cachedDate;
        await using (var volume = await MountVolume(stream))
        {
            await volume.CreateFile("file");
            await volume.SetDate("file", date);

            // act - flush volume
            await volume.Flush();
            cachedDate = (await volume.FindEntry("file")).Entry.Date;
        }

        // assert - dates are equal
        await using (var volume = await MountVolume(stream))
        {
            Assert.Equal((await volume.FindEntry("file")).Entry.Date, cachedDate);
        }
    }

    private static async Task<byte[]> WriteFile(Pfs3Volume volume, string name, Random random)
    {
        var data = new byte[random.Next(0, 6000)];
        random.NextBytes(data);
        await using var stream = await volume.OpenFile(name, FileMode.Write, true);
        await stream.WriteAsync(data, 0, data.Length);
        return data;
    }

    private static async Task AssertVolume(Pfs3Volume volume,
        Dictionary<string, Dictionary<string, (byte[] Data, string Comment)>> model)
    {
        foreach (var (directory, files) in model)
        {
            await volume.ChangeDirectory("/" + directory);
            var entries = (await volume.ListEntries()).Where(x => x.Type == EntryType.File).ToList();
            Assert.Equal(files.Keys.OrderBy(x => x, StringComparer.Ordinal),
                entries.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal));
            foreach (var entry in entries)
            {
                Assert.Equal(files[entry.Name].Comment, entry.Comment ?? string.Empty);
                await using var stream = await volume.OpenFile(entry.Name, FileMode.Read);
                using var content = new MemoryStream();
                await stream.CopyToAsync(content);
                Assert.Equal(files[entry.Name].Data, content.ToArray());
            }
        }
    }
}
