using System;
using System.Text;

namespace Assimalign.Cohesion.Database.Types.Internal;

/// <summary>
/// Reads a validated string as folded scalars. A decomposition can leave up to
/// two more scalars to emit before the next input character.
/// </summary>
internal ref struct FoldedText
{
    private ReadOnlySpan<char> _remaining;
    private readonly bool _stripMarks;
    private int _second;
    private int _third;

    internal FoldedText(ReadOnlySpan<char> value, bool stripMarks)
    {
        _remaining = value;
        _stripMarks = stripMarks;
        _second = _third = -1;
    }

    internal readonly bool IsEmpty => _remaining.IsEmpty && _second < 0;

    internal int Next()
    {
        if (_second >= 0)
        {
            int scalar = _second;
            _second = _third;
            _third = -1;
            return scalar;
        }

        while (!_remaining.IsEmpty)
        {
            int scalar = _remaining[0];
            if (scalar < 128)
            {
                _remaining = _remaining[1..];
                return CollationUnicodeData.FoldAscii(scalar);
            }
            if (char.IsHighSurrogate((char)scalar))
            {
                scalar = char.ConvertToUtf32((char)scalar, _remaining[1]);
                _remaining = _remaining[2..];
            }
            else
            {
                _remaining = _remaining[1..];
            }

            if (scalar < Common.Limit)
            {
                int mapped = Common.Mappings[scalar + (_stripMarks ? Common.Limit : 0)];
                if (mapped < 0) { continue; }
                return mapped;
            }
            ulong[] pages = _stripMarks ? Pages.WithoutAccents : Pages.Case;
            if ((pages[scalar >> 14] & (1UL << ((scalar >> 8) & 63))) == 0) { return scalar; }
            if (!_stripMarks) { return CollationUnicodeData.FoldCase(scalar); }
            int folded = WithoutAccents(scalar);
            if (folded >= 0) { return folded; }
        }
        return -1;
    }

    private int WithoutAccents(int scalar)
    {
        Span<int> scalars = stackalloc int[CollationUnicodeData.MaxScalarsPerRune];
        int count = CollationUnicodeData.FoldWithoutAccents(scalar, scalars);
        if (count > 1) { _second = scalars[1]; }
        if (count > 2) { _third = scalars[2]; }
        return count == 0 ? -1 : scalars[0];
    }

    // Leave room for a whole surrogate pair. A chunk can end inside a decomposition.
    internal int Write(scoped Span<char> destination)
    {
        int written = 0;
        while (destination.Length - written >= 2 && !IsEmpty)
        {
            if (_second < 0 && _remaining[0] < 128)
            {
                Ascii.ToLower(_remaining, destination[written..], out int count);
                _remaining = _remaining[count..];
                written += count;
                continue;
            }
            int scalar = Next();
            if (scalar < 0) { break; }
            written += new Rune(scalar).EncodeToUtf16(destination[written..]);
        }
        return written;
    }

    // Build only on the first non-ASCII path that needs each table. Unicode 17
    // Latin, Greek and Cyrillic in this range yield one small scalar or no scalar.
    private static class Common
    {
        internal const int Limit = 0x500;
        internal static readonly short[] Mappings = CreateMappings();

        private static short[] CreateMappings()
        {
            var result = new short[2 * Limit];
            Span<int> scalars = stackalloc int[CollationUnicodeData.MaxScalarsPerRune];
            for (int i = 128; i < Limit; i++)
            {
                result[i] = checked((short)CollationUnicodeData.FoldCase(i));
                int count = CollationUnicodeData.FoldWithoutAccents(i, scalars);
                result[i + Limit] = count == 0 ? (short)-1 : checked((short)scalars[0]);
            }
            return result;
        }
    }

    private static class Pages
    {
        internal static readonly ulong[] Case = CollationUnicodeData.MappedPages(false);
        internal static readonly ulong[] WithoutAccents = CollationUnicodeData.MappedPages(true);
    }
}
