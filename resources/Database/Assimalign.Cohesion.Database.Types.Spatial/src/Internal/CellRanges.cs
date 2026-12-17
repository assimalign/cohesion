using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class CellRanges
{
    internal static SpatialKeyRange[] Merge(ReadOnlySpan<SpatialCell> covering)
    {
        if (covering.IsEmpty) { return []; }
        var ranges = new List<SpatialKeyRange>();
        SpatialCell? previous = null;
        foreach (var cell in covering)
        {
            ranges.Add(cell.LeafRange);
            // All higher ancestors of a shared parent have already been added.
            for (var parent = cell.Parent; parent is { } ancestor; parent = ancestor.Parent)
            {
                if (previous is { } prior && ancestor.Contains(prior)) { break; }
                ranges.Add(new(ancestor.Id, ancestor.Id));
            }
            previous = cell;
        }

        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        int last = 0;
        for (int i = 1; i < ranges.Count; i++)
        {
            var current = ranges[last];
            var next = ranges[i];
            if (next.Start > current.End + 1) { ranges[++last] = next; }
            else if (next.End > current.End) { ranges[last] = new(current.Start, next.End); }
        }
        ranges.RemoveRange(last + 1, ranges.Count - last - 1);
        return ranges.ToArray();
    }

    // Both inputs are sorted and disjoint within themselves. A coarser
    // neighbourhood contains its predecessor, including the exact ancestor keys.
    internal static IEnumerable<SpatialKeyRange> Difference(SpatialKeyRange[] outer, SpatialKeyRange[] inner)
    {
        int i = 0;
        foreach (var range in outer)
        {
            ulong start = range.Start;
            while (i < inner.Length && inner[i].Start <= range.End)
            {
                if (start < inner[i].Start) { yield return new(start, inner[i].Start - 1); }
                start = inner[i++].End + 1;
            }
            if (start <= range.End) { yield return new(start, range.End); }
        }
    }
}
