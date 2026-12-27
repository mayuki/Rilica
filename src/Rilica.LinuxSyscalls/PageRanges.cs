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

    /// <summary>Whether ranges have all that is between two addresses.</summary>
    public static bool Cover(List<(long Start, long End)> ranges, long start, long end) =>
        Within(ranges, start, end).Sum(static range => range.End - range.Start) >= end - start;

    /// <summary>The parts of ranges that are between two addresses.</summary>
    public static IEnumerable<(long Start, long End)> Within(List<(long Start, long End)> ranges, long start, long end)
    {
        foreach (var range in ranges)
        {
            if (range.Start < end && range.End > start)
            {
                yield return (Math.Max(range.Start, start), Math.Min(range.End, end));
            }
        }
    }
}
