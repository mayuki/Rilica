namespace Rilica.LinuxSyscalls;

/// <summary>Ranges of pages, by address: what a program still has of what it was given at once.</summary>
internal static class PageRanges
{
    /// <summary>Takes what is between two addresses out of ranges that are in order.</summary>
    public static void Remove(List<(long Start, long End)> ranges, long start, long end)
    {
        for (int i = ranges.Count - 1; i >= 0; i--)
        {
            var range = ranges[i];
            if (range.End <= start || range.Start >= end)
            {
                continue;
            }

            ranges.RemoveAt(i);
            if (range.End > end)
            {
                ranges.Insert(i, (end, range.End));
            }

            if (range.Start < start)
            {
                ranges.Insert(i, (range.Start, start));
            }
        }
    }
}
