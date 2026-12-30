using System;
using System.Buffers;
using System.Text;

using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types.Tests;

// Reference implementation using the pinned table searches directly. Keep the
// scalar walk, string construction and byte escaping independent of the fast paths.
internal static class CollationOracle
{
    internal static string Normalize(Collation collation, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StringBuilder? result = collation == Collation.Binary ? null : new StringBuilder(value.Length);
        ReadOnlySpan<char> remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out Rune rune, out int consumed) != OperationStatus.Done)
            {
                throw new DatabaseTypeException(ErrorMessages.CollationNormalizeDatabaseType2);
            }

            remaining = remaining[consumed..];
            if (collation == Collation.CaseAccentInsensitive)
            {
                AppendWithoutAccents(result!, rune.Value);
            }
            else if (result is not null)
            {
                result.Append(new Rune(CollationUnicodeData.FoldCase(rune.Value)).ToString());
            }
        }

        return result?.ToString() ?? value;
    }

    private static void AppendWithoutAccents(StringBuilder result, int scalar)
    {
        int syllable = scalar - 0xAC00;
        if ((uint)syllable < 11172)
        {
            result.Append((char)(0x1100 + syllable / 588));
            result.Append((char)(0x1161 + syllable % 588 / 28));
            if (syllable % 28 != 0) { result.Append((char)(0x11A7 + syllable % 28)); }
        }
        else if (CollationUnicodeData.TryDecompose(scalar, out int first, out int second))
        {
            AppendWithoutAccents(result, first);
            if (second != 0) { AppendWithoutAccents(result, second); }
        }
        else if (!CollationUnicodeData.IsMark(scalar))
        {
            result.Append(new Rune(CollationUnicodeData.FoldCase(scalar)).ToString());
        }
    }

    internal static byte[] GetSortKey(Collation collation, string value)
        => Encoding.UTF8.GetBytes(Normalize(collation, value));

    internal static byte[] EncodeKey(Collation collation, byte[] payload)
    {
        var bytes = new System.Collections.Generic.List<byte> { (byte)DatabaseType.String, collation.Id };
        foreach (byte value in payload)
        {
            bytes.Add(value);
            if (value == 0) { bytes.Add(0xFF); }
        }
        bytes.Add(0);
        bytes.Add(0);
        return bytes.ToArray();
    }

    internal static int CompareCodePoints(string left, string right)
    {
        int i = 0, j = 0;
        while (i < left.Length && j < right.Length)
        {
            int leftCodePoint = char.ConvertToUtf32(left, i);
            int rightCodePoint = char.ConvertToUtf32(right, j);
            if (leftCodePoint != rightCodePoint)
            {
                return leftCodePoint < rightCodePoint ? -1 : 1;
            }

            i += char.IsSurrogatePair(left, i) ? 2 : 1;
            j += char.IsSurrogatePair(right, j) ? 2 : 1;
        }

        return (left.Length - i).CompareTo(right.Length - j);
    }
}
