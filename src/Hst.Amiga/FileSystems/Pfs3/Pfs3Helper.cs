namespace Hst.Amiga.FileSystems.Pfs3
{
    using System;
    using System.IO;
    using System.Threading.Tasks;
    using RigidDiskBlocks;

    internal static class Pfs3Helper
    {
        public static async Task<globaldata> Mount(Stream stream, PartitionBlock partitionBlock)
        {
            return await Mount(stream, partitionBlock.Sectors, partitionBlock.BlocksPerTrack,
                partitionBlock.Surfaces, partitionBlock.LowCyl, partitionBlock.HighCyl, partitionBlock.NumBuffer,
                partitionBlock.BlockSize, partitionBlock.Mask);
        }

        public static async Task<globaldata> Mount(Stream stream, uint sectors, uint blocksPerTrack, uint surfaces, uint lowCyl,
            uint highCyl, uint numBuffer, uint blockSize, uint mask)
        {
            var g = Init.CreateGlobalData(sectors, blocksPerTrack, surfaces, lowCyl, highCyl, numBuffer, mask);
            g.stream = stream;

            Init.Initialize(g);
            
            var rootBlock = await Volume.GetCurrentRoot(g);
            
            await Volume.DiskInsertSequence(rootBlock, g);

            return g;
        }

        /// <summary>
        /// Write changes to disk. Unchanged blocks are kept in cache.
        /// </summary>
        /// <param name="g"></param>
        public static async Task Flush(globaldata g)
        {
            Lru.UnlockBlocks(g);

            if (g.stream.CanWrite)
            {
                await Update.UpdateDisk(g);
            }
            
            g.currentvolume.anodechainlist.Clear();
            await Disk.Device(g).FlushAsync();
        }

        /// <summary>
        /// Write changes to disk and free cached blocks.
        /// </summary>
        /// <param name="g"></param>
        public static async Task Unmount(globaldata g)
        {
            await Flush(g);
            Volume.FreeVolumeResources(g.currentvolume, g);
        }

        public static int CalculateBitmapBlocksCount(int bitmapsCount, globaldata g)
        {
            var bitmapsPerBlock = g.blocksize / Amiga.SizeOf.ULong;
            var bitmapsPerFirstBlock = (g.blocksize - (Amiga.SizeOf.UWord * 2) - (Amiga.SizeOf.ULong * 2)) / Amiga.SizeOf.ULong;

            return bitmapsCount > bitmapsPerFirstBlock
                ? Convert.ToInt32(Math.Ceiling((double)(bitmapsCount - bitmapsPerFirstBlock) / bitmapsPerBlock) + 1)
                : 1;
        }
    }
}