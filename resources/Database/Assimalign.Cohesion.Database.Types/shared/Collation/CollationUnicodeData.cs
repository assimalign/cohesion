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
    internal const int MaxScalarsPerRune = 3;
    internal const int MaxSortKeyBytesPerRune = 4 * MaxScalarsPerRune;

    internal static int WriteSortKey(Collation collation, Rune rune, Span<byte> destination)
    {
        if (collation == Collation.Binary) { return rune.EncodeToUtf8(destination); }
        if (rune.IsAscii)
        {
            destination[0] = (byte)FoldAscii(rune.Value);
            return 1;
        }
        if (collation == Collation.CaseInsensitive)
        {
            return new Rune(FoldCase(rune.Value)).EncodeToUtf8(destination);
        }

        Span<int> scalars = stackalloc int[MaxScalarsPerRune];
        int count = FoldWithoutAccents(rune.Value, scalars);
        int written = 0;
        foreach (int scalar in scalars[..count])
        {
            written += new Rune(scalar).EncodeToUtf8(destination[written..]);
        }
        return written;
    }

    // ASCII has no canonical decompositions or marks. Only A-Z have case mappings,
    // so setting bit 5 for those letters implements both folding collations.
    internal static int FoldAscii(int scalar) => (uint)(scalar - 'A') <= 'Z' - 'A' ? scalar | 32 : scalar;

    internal static int FoldCase(int scalar)
    {
        int index = Find(scalar, CaseMappings, 2);
        return index < 0 ? scalar : CaseMappings[index + 1];
    }

    internal static int FoldWithoutAccents(int scalar, Span<int> destination)
    {
        // UAX #15 Hangul decomposition is algorithmic and absent from UnicodeData.txt.
        int syllable = scalar - 0xAC00;
        if ((uint)syllable < 11172)
        {
            destination[0] = 0x1100 + syllable / 588;
            destination[1] = 0x1161 + syllable % 588 / 28;
            if (syllable % 28 == 0) { return 2; }
            destination[2] = 0x11A7 + syllable % 28;
            return 3;
        }

        if (TryDecompose(scalar, out int first, out int second))
        {
            int count = FoldWithoutAccents(first, destination);
            if (second != 0) { count += FoldWithoutAccents(second, destination[count..]); }
            return count;
        }

        // Canonical ordering only reorders combining marks. All Unicode 17.0
        // characters with a nonzero combining class are marks removed here.
        if (IsMark(scalar)) { return 0; }
        destination[0] = FoldCase(scalar);
        return 1;
    }

    internal static bool TryDecompose(int scalar, out int first, out int second)
    {
        int index = Find(scalar, CanonicalDecompositions, 3);
        first = index < 0 ? 0 : CanonicalDecompositions[index + 1];
        second = index < 0 ? 0 : CanonicalDecompositions[index + 2];
        return index >= 0;
    }

    internal static bool IsMark(int scalar)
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

    // One bit per 256-code-point page. A clear bit proves the fold is the identity.
    internal static ulong[] MappedPages(bool stripMarks)
    {
        var pages = new ulong[0x110000 / (256 * 64)];
        for (int i = 0; i < CaseMappings.Length; i += 2) { Include(CaseMappings[i]); }
        if (stripMarks)
        {
            for (int i = 0; i < CanonicalDecompositions.Length; i += 3) { Include(CanonicalDecompositions[i]); }
            for (int i = 0; i < MarkRanges.Length; i += 2)
            {
                for (int page = MarkRanges[i] & ~255; page <= MarkRanges[i + 1]; page += 256) { Include(page); }
            }
            for (int page = 0xAC00; page <= 0xD7A3; page += 256) { Include(page); }
        }
        return pages;

        void Include(int scalar) => pages[scalar >> 14] |= 1UL << ((scalar >> 8) & 63);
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
