// Operand sorting follows PostgreSQL REL_17_11 src/include/lib/sort_template.h.
// The PostgreSQL and Regents notices are in docs/POSTGRESQL_LICENSE.txt.
using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

// ts_rank removes duplicate *spellings* after sorting. When exact and prefix
// operands share a spelling the retained flag depends on PostgreSQL's tie order.
// Model the partition order in REL_17_11 src/include/lib/sort_template.h:297-396.
internal static class TextRankOperandSort
{
    internal static void Sort(List<TextQueryNode> terms)
    {
        var ranges = new Stack<(int Start, int Length)>();
        ranges.Push((0, terms.Count));
        while (ranges.TryPop(out var range))
        {
            int start = range.Start;
            int end = start + range.Length;
            int firstInversion = start + 1;
            while (firstInversion < end && Compare(terms, firstInversion - 1, firstInversion) <= 0)
            {
                firstInversion++;
            }

            if (firstInversion == end) { continue; }
            if (range.Length < 7)
            {
                for (int i = firstInversion; i < end; i++)
                {
                    for (int j = i; j > start && Compare(terms, j - 1, j) > 0; j--)
                    {
                        Swap(terms, j - 1, j);
                    }
                }

                continue;
            }

            int middle = start + range.Length / 2;
            if (range.Length > 7)
            {
                int first = start, last = end - 1;
                if (range.Length > 40)
                {
                    int step = range.Length / 8;
                    first = Median(terms, first, first + step, first + 2 * step);
                    middle = Median(terms, middle - step, middle, middle + step);
                    last = Median(terms, last - 2 * step, last - step, last);
                }

                middle = Median(terms, first, middle, last);
            }

            Swap(terms, start, middle);
            int low = start + 1, leftEqual = low, high = end - 1, rightEqual = high;
            while (low <= high)
            {
                int comparison = Compare(terms, low, start);
                if (comparison <= 0)
                {
                    if (comparison == 0) { Swap(terms, low, leftEqual++); }
                    low++;
                    continue;
                }

                comparison = Compare(terms, high, start);
                if (comparison >= 0)
                {
                    if (comparison == 0) { Swap(terms, high, rightEqual--); }
                    high--;
                    continue;
                }

                Swap(terms, low++, high--);
            }

            int smaller = low - leftEqual;
            int larger = rightEqual - high;
            int swaps = Math.Min(leftEqual - start, smaller);
            for (int i = 0; i < swaps; i++) { Swap(terms, start + i, low - swaps + i); }
            swaps = Math.Min(end - rightEqual - 1, larger);
            for (int i = 0; i < swaps; i++) { Swap(terms, low + i, end - swaps + i); }
            if (smaller > 1) { ranges.Push((start, smaller)); }
            if (larger > 1) { ranges.Push((end - larger, larger)); }
        }
    }

    private static int Compare(List<TextQueryNode> terms, int i, int j)
        => TextValidation.Compare(terms[i].Text!, terms[j].Text!);

    private static void Swap(List<TextQueryNode> terms, int i, int j)
        => (terms[i], terms[j]) = (terms[j], terms[i]);

    private static int Median(List<TextQueryNode> terms, int first, int middle, int last)
    {
        if (Compare(terms, first, middle) < 0)
        {
            if (Compare(terms, middle, last) < 0) { return middle; }
            return Compare(terms, first, last) < 0 ? last : first;
        }

        if (Compare(terms, middle, last) > 0) { return middle; }
        return Compare(terms, first, last) < 0 ? first : last;
    }
}
