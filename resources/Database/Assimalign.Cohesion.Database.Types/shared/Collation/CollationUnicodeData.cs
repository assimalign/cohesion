using System;
using System.Text;

// Deviates from the repo RootNamespace rule per shared-source design. Types and SQL use the same pinned Unicode tables.
namespace Assimalign.Cohesion.Database.Types.Internal;

/// <summary>
/// Applies the pinned Unicode mappings without runtime globalization services.
/// </summary>
internal static partial class CollationUnicodeData
{
    // Unicode 17 decomposes to at most three surviving scalars (including Hangul).
    // U+16D6A attains the bound with three four-byte scalars.
    internal const int MaxSortKeyBytesPerRune = 12;

    internal static int WriteSortKey(Collation collation, Rune rune, Span<byte> destination)
    {
        if (collation.Id == Collation.CaseAccentInsensitive.Id)
        {
            return WriteWithoutAccents(rune.Value, destination, null);
        }

        if (collation.Id != Collation.Binary.Id) { rune = new Rune(FoldCase(rune.Value)); }
        return rune.EncodeToUtf8(destination);
    }

    internal static int FoldCase(int scalar)
    {
        int index = Find(scalar, CaseMappings, 2);
        return index < 0 ? scalar : CaseMappings[index + 1];
    }

    internal static void AppendWithoutAccents(StringBuilder result, int scalar)
        => WriteWithoutAccents(scalar, default, result);

    // Normalize builds text. Bounded key writers send the same scalars directly to UTF-8.
    private static int WriteWithoutAccents(int scalar, Span<byte> destination, StringBuilder? text)
    {
        // UAX #15 Hangul decomposition is algorithmic and absent from UnicodeData.txt.
        const int hangulBase = 0xAC00;
        const int hangulCount = 11172;
        int syllable = scalar - hangulBase;
        if ((uint)syllable < hangulCount)
        {
            int written = WriteJamo(0x1100 + syllable / 588, destination, text);
            written += WriteJamo(0x1161 + syllable % 588 / 28, destination[written..], text);
            if (syllable % 28 != 0)
            {
                written += WriteJamo(0x11A7 + syllable % 28, destination[written..], text);
            }

            return written;
        }

        int index = Find(scalar, CanonicalDecompositions, 3);
        if (index >= 0)
        {
            int written = WriteWithoutAccents(CanonicalDecompositions[index + 1], destination, text);
            if (CanonicalDecompositions[index + 2] != 0)
            {
                written += WriteWithoutAccents(CanonicalDecompositions[index + 2], destination[written..], text);
            }

            return written;
        }

        // Canonical ordering only reorders combining marks. All Unicode 17.0
        // characters with a nonzero combining class are marks removed here.
        if (IsMark(scalar)) { return 0; }
        var folded = new Rune(FoldCase(scalar));
        if (text is null) { return folded.EncodeToUtf8(destination); }
        text.Append(folded.ToString());
        return 0;
    }

    private static int WriteJamo(int scalar, Span<byte> destination, StringBuilder? text)
    {
        if (text is null) { return new Rune(scalar).EncodeToUtf8(destination); }
        text.Append((char)scalar);
        return 0;
    }

    private static bool IsMark(int scalar)
    {
        ReadOnlySpan<int> ranges = MarkRanges;
        int low = 0, high = ranges.Length / 2 - 1;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            if (scalar < ranges[middle * 2])
            {
                high = middle - 1;
            }
            else if (scalar > ranges[middle * 2 + 1])
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private static int Find(int scalar, ReadOnlySpan<int> table, int width)
    {
        int low = 0, high = table.Length / width - 1;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            int key = table[middle * width];
            if (scalar < key)
            {
                high = middle - 1;
            }
            else if (scalar > key)
            {
                low = middle + 1;
            }
            else
            {
                return middle * width;
            }
        }

        return -1;
    }
}
