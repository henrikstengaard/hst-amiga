# Professional File System 3

PFS3 directory contains classes to read and write partitions with Professional File System 3 (PFS3). Professional File System 3 is a popular file system used by Amiga computers. 

PFS3 is originally developed by Michiel Pelt.

The code is based on pfs3aio (https://github.com/tonioni/pfs3aio) by Toni Wilen and is almost identical to it's C code with exceptions of structs used to read and write data, unions and moving pointers.

## Changes and improvements

Following changes and improvements have been made compared to the original PFS3.

### New anode block marks index block changed

New anode block adds the new anode block to it's index block, but the index block does not get change flag set to true indicating it contains changes.
The change flag is now set to ensure the cached index block is properly marked changed to avoid it gets overwritten by other blocks as it appears unchanged with changed flag set to false.

### Moved lock of bitmap block in allocate blocks ac

Locking bitmap block has been moved earlier in allocate blocks ac
to ensure it's locked before possible allocating and saving anode.
If bitmap block is not locked it will get replaced with an anode block.

### Use of LRU array is disabled

PFS3 uses a LRU array initially allocated to 150 LRU cached blocks, if partition number of buffers are 30. This only seems to be used for allocating additional LRU cached blocks, when LRU pool is empty. LRU pool occasionally runs empty when it's blocks are flushed and written to disk. When LRU pool is empty, 5 new LRU cached blocks are allocated and added to LRU array expanding it over time.

To avoid this use of LRU array is disabled by default and new LRU cached blocks are added directly to LRU pool.

### Blocks indexed in dictionaries instead of linked lists

PFS3 adds cached anode, bitmap, bitmap index, index, dir, del dir and super blocks to linked lists in it's volume data, which are used to find cached blocks by either block no. or seq no.

The linked lists have been replaced with dictionaries to improve speed determining if a block exists in cache.

### Block cache grows to its size and is larger

PFS3 allocates its LRU cached blocks when mounting. As use of LRU array is disabled, LRU pool starts empty and
only 5 blocks were added at a time, when all cached blocks were locked. Otherwise the least recently used block was reused, so
the cache stayed at a few blocks and directories larger than that were read and parsed again for each lookup.

New LRU cached blocks are now added until the cache has its size. Cache size is at least 2400 blocks independent of number
of buffers for the partition, where PFS3 uses 150 blocks for the default of 30 buffers and max 600 blocks, as memory
isn't limited like on an Amiga.

### Cached blocks are kept when flushing

Flushing a volume freed all cached blocks, so they had to be read and parsed again after each flush. Cached blocks are now
kept, when volume is flushed, and freed when volume is disposed. Like before, changes made to the partition by others, while
it's mounted, are not supported.

Dates, names and comments of dir entries are changed to the values read back from disk, when they are written: dates have a
precision of 1/50 second and characters not in ISO-8859-1 are replaced.

### Cached blocks are unlocked for each operation

PFS3 unlocks all cached blocks for each packet it handles. This was not ported, so a block locked stayed locked and the cache was
filled with locked dir blocks, when reading many directories without flushing. Blocks are now unlocked at the start of each
operation and when volume is flushed. Dir blocks of open files stay locked, where PFS3 allows them to be reused and loads them
again.

### Index block marked changed when removing empty anode blocks

PFS3 marks the index block changed, when removing the reference to an empty anode block. This was missing and the
reference could remain on disk, if the index block was written before removing the anode block.

### Dir entry names compared without upper casing each name

Searching a directory compares names character by character instead of creating an upper cased copy of each name.

## Blocks

See [Blocks](Blocks) page for details about blocks used by PFS3.

## Move and resize partition

`Pfs3Mover` moves a partition to a new location and `Pfs3Resizer` expands or shrinks the file system within the
cylinders available before and after the partition. See
[Move and resize partitions](../../RigidDiskBlocks/readme.md#move-and-resize-partitions) for details.

The reserved area at the start of the partition keeps its size when resizing. Expanding adds bitmap blocks and
bitmap index blocks in the reserved area, so the size can't be increased, if the reserved area has no free blocks
left. Expanding a volume formatted without super index mode (5 GB or smaller) beyond 5 GB and expanding beyond
the max size for the reserved block size of the volume isn't supported. When shrinking, file data in the area
cut off is relocated to free blocks and anodes are updated. Fragmented data uses free anodes in existing anode
blocks. Deleted files with data in the area cut off are removed from the deldir and surplus bitmap blocks are
freed.

```c#
var result = await Pfs3Resizer.Resize(stream, 1, new PartitionResizeOptions { NewHighCyl = 2000 });
```

## Block size

PFS3 ignores file system block size set on partition blocks in RDB. Internally PFS3 determines a variable block size for it's reserved area of the partition based on the size of the partition. The data area of the partition always use block size of 512 bytes.

## DOS types

| DOS type | DOS type hex | Description                                                                                            |
|----------|--------------|--------------------------------------------------------------------------------------------------------|
| PFS\3    | 0x50465303   | Normal version.                                                                                        |
| PDS\3    | 0x50445303   | Direct SCSI version, true SCSI controller supports up to drive's max capacity, if it is less than 2TB. |

## Usage

The usage section describes how to use classes for reading and writing PFS3 partitions.

### Formatting a partition with PFS3

Example of quick formatting a partition block in a stream with PFS3 and volume name "Workbench":
```
await Pfs3Formatter.FormatPartition(stream, partitionBlock, "Workbench");
```

### Mounting a PFS3 volume

First the PFS3 volume has to be mounted using Pfs3Volume class. Mounted Pfs3 volume has current directory set to root directory by default. PFS3 volume implements disposable and will automatically unmount with a using statement.

Example of mounting a PFS3 volume from a partition block in a stream:
```
var pfs3Volume = await Pfs3Volume.Mount(stream, partitionBlock);
```

### List entries

Example of listing entries from current directory:
```
var entries = await pfs3Volume.ListEntries();
```

### Change directory

Example of changing current directory to relative path from current directory:
```
await pfs3Volume.ChangeDirectory("New Dir");
```

Example of changing current directory to absolute path from root directory:
```
await pfs3Volume.ChangeDirectory("/New Dir");
```

### Creating a directory

Example of creating a directory in current directory:
```
await pfs3Volume.CreateDirectory("New Dir");
```

### Creating a file

Example of creating a file in current directory:
```
await pfs3Volume.CreateFile("New File");
```

### Opening a file

Opening a file returns a stream for read and write data to and from files.

Example of opening a file in current directory:
```
var stream = await pfs3Volume.OpenFile("New File");
```

### Reading data from a file

Reading data from a file is done using the stream returned from opening a file.

Example of reading data from a file in current directory:
```
await using (var entryStream = await pfs3Volume.OpenFile("New File", false))
{
    var buffer = new byte[entryStream.Length];
    var bytesRead = await entryStream.ReadAsync(buffer, 0, buffer.Length);
}
```

### Writing data to a file

Writing data to a file is done using the stream returned from opening a file.

Example of writing data to a file in current directory:
```
var buffer = AmigaTextHelper.GetBytes("New file with some text.");
await using (var entryStream = await pfs3Volume.OpenFile("New File", true))
{
    await entryStream.WriteAsync(buffer, 0, buffer.Length);
}
```

### Seek to a position in file

Seek to a position in a file can be used to change position with in the file to read or write.

Example of seeking to a position in file in current directory:
```
await using (var entryStream = await pfs3Volume.OpenFile("New File", false))
{
    entryStream.Seek(10, SeekOrigin.Begin);
}

```

### Deleting a file or directory

Example of deleting a file in current directory:
```
await pfs3Volume.Delete("New File");
```

Example of deleting a directory in current directory:
```
await pfs3Volume.Delete("New Dir");
```

### Rename a file or directory

Example of renaming a file in current directory:
```
await pfs3Volume.Rename("New File", "Renamed File");
```

### Move a file or directory

Example of moving a file from current directory to a sub directory:
```
await pfs3Volume.Rename("New File", "New Dir/Moved File");
```

### Set comment for a file

Example of setting a comment for a file from current directory:
```
await pfs3Volume.SetComment("New File", "Comment for file");
```

### Set protection bits for a file

Example of setting read and write protection bits for a file from current directory:
```
await pfs3Volume.SetProtectionBits("New File", ProtectionBits.Write | ProtectionBits.Read);
```

### Set date for a file

Example of setting date for a file from current directory:
```
await pfs3Volume.SetDate("New File", DateTime.Now.AddDays(-10));
```