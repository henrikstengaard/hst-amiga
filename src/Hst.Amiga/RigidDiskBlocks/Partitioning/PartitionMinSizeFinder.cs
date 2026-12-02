namespace Hst.Amiga.RigidDiskBlocks.Partitioning
{
    using System;
    using System.Collections.Generic;
    using System.Threading.Tasks;

    /// <summary>
    /// Finds min number of cylinders a partition can be shrunk to by planning the resize for different sizes.
    /// </summary>
    internal static class PartitionMinSizeFinder
    {
        /// <summary>
        /// Find min cylinders. The search starts at lower bound, which is the min size for most partitions, and
        /// increases size until a plan succeeds. Cylinders returned are always planned successfully or the current
        /// cylinders.
        /// </summary>
        /// <param name="lowerBound">Cylinders required to store blocks used, smaller sizes are never possible.</param>
        /// <param name="currentCylinders">Current cylinders of partition.</param>
        /// <param name="plan">Plan resize to cylinders, throws PartitionOperationException if not possible.</param>
        /// <param name="messages">Messages.</param>
        public static async Task<uint> Find(long lowerBound, uint currentCylinders, Func<uint, Task> plan,
            IList<string> messages)
        {
            if (lowerBound >= currentCylinders)
            {
                return currentCylinders;
            }

            async Task<string> Plan(uint cylinders)
            {
                try
                {
                    await plan(cylinders);
                    return null;
                }
                catch (PartitionOperationException e)
                {
                    return e.Message;
                }
            }

            var candidate = (uint)Math.Max(1, lowerBound);
            var tooSmall = candidate - 1;
            long step = 1;
            string error;
            while ((error = await Plan(candidate)) != null)
            {
                tooSmall = candidate;
                if (candidate >= currentCylinders - 1)
                {
                    messages.Add($"Partition can't be shrunk: {error}");
                    return currentCylinders;
                }

                candidate = (uint)Math.Min(currentCylinders - 1, candidate + step);
                step *= 2;
            }

            var min = candidate;
            while (min - tooSmall > 1)
            {
                var middle = tooSmall + (min - tooSmall) / 2;
                if (await Plan(middle) == null)
                {
                    min = middle;
                }
                else
                {
                    tooSmall = middle;
                }
            }

            return min;
        }
    }
}
