using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types;

/// <summary>
/// A named, stable rule for string comparison, equality, hashing, and index encoding.
/// </summary>
/// <remarks>
/// The three index-backed collations use pinned Unicode 17.0 data and UTF-8 byte
/// order. Their meaning is independent of the current culture, ICU version, and
/// invariant globalization. Identifiers are persisted and must never be renumbered.
/// </remarks>
public sealed class Collation
{
    private Collation(byte id, string name)
    {
        Id = id;
        Name = name;
    }

    /// <summary>Gets Unicode code-point order, equivalent to unmodified UTF-8 byte order.</summary>
    public static Collation Binary { get; } = new(0, "binary");

    /// <summary>Gets Unicode 17.0 default simple case folding followed by UTF-8 byte order.</summary>
    public static Collation CaseInsensitive { get; } = new(2, "case_insensitive");

    /// <summary>
    /// Gets Unicode 17.0 canonical decomposition with all combining marks removed,
    /// followed by default simple case folding and UTF-8 byte order.
    /// </summary>
    public static Collation CaseAccentInsensitive { get; } = new(3, "case_accent_insensitive");

    /// <summary>Gets the stable identifier persisted inside encoded keys.</summary>
    public byte Id { get; }

    /// <summary>Gets the SQL collation name.</summary>
    public string Name { get; }

    /// <summary>Resolves a collation from its persisted identifier.</summary>
    /// <param name="id">The persisted collation identifier.</param>
    /// <returns>The collation.</returns>
    /// <exception cref="DatabaseTypeException">The identifier is unknown.</exception>
    public static Collation FromId(byte id) => id switch
    {
        0 => Binary,
        2 => CaseInsensitive,
        3 => CaseAccentInsensitive,
        _ => throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CollationFromIdDatabaseType, id)),
    };

    /// <summary>Resolves a built-in SQL collation name, ignoring ASCII letter case.</summary>
    /// <param name="name">The collation name.</param>
    /// <returns>The collation.</returns>
    /// <exception cref="DatabaseTypeException">The name is unknown or names an unsupported collation.</exception>
    public static Collation FromName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Equals("binary", StringComparison.OrdinalIgnoreCase))
        {
            return Binary;
        }
        if (name.Equals("case_insensitive", StringComparison.OrdinalIgnoreCase))
        {
            return CaseInsensitive;
        }
        if (name.Equals("case_accent_insensitive", StringComparison.OrdinalIgnoreCase))
        {
            return CaseAccentInsensitive;
        }
        throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CollationFromNameDatabaseType, name));
    }

    /// <summary>Compares two strings under this collation.</summary>
    /// <param name="left">The first string.</param>
    /// <param name="right">The second string.</param>
    /// <returns>Negative, zero, or positive per standard comparison semantics.</returns>
    /// <exception cref="DatabaseTypeException">Either string contains invalid UTF-16.</exception>
    public int Compare(string left, string right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (this == Binary && IsAscii(left) && IsAscii(right))
        {
            return left.AsSpan().SequenceCompareTo(right);
        }
        Validate(left);
        if (ReferenceEquals(left, right)) { return 0; }
        Validate(right);

        int common = left.AsSpan().CommonPrefixLength(right);
        if (this == Binary)
        {
            if (common == left.Length || common == right.Length) { return left.Length - right.Length; }
            return Order(left[common]) - Order(right[common]);
        }

        return CompareFolded(left, right, common);
    }

    private int CompareFolded(string left, string right, int common)
    {
        // Identical scalars have identical expansions. A shared high surrogate
        // with different low surrogates is only half a scalar, so keep it.
        if (common > 0 && char.IsHighSurrogate(left[common - 1])) { common--; }
        var first = new FoldedText(left.AsSpan(common), this == CaseAccentInsensitive);
        var second = new FoldedText(right.AsSpan(common), this == CaseAccentInsensitive);
        while (true)
        {
            int a = first.Next(), b = second.Next();
            if (a != b || a < 0) { return a - b; }
        }
    }

    // A high surrogate begins a scalar above every BMP value. Low surrogates
    // can differ here only after the same high surrogate, already in scalar order.
    private static int Order(char unit) => char.IsHighSurrogate(unit) ? unit + 0x2800 : unit;

    private static bool IsAscii(ReadOnlySpan<char> value)
    {
        // Two overlapping loads cover a short string, including an unaligned tail.
        if (Vector128.IsHardwareAccelerated && value.Length is >= 8 and <= 16)
        {
            ReadOnlySpan<ushort> units = MemoryMarshal.Cast<char, ushort>(value);
            var bits = Vector128.Create(units) | Vector128.Create(units[^8..]);
            return (bits & Vector128.Create((ushort)0xFF80)) == Vector128<ushort>.Zero;
        }
        return Ascii.IsValid(value);
    }

    private static void Validate(ReadOnlySpan<char> value)
    {
        int index = value.IndexOfAnyInRange('\uD800', '\uDFFF');
        if (index >= 0) { ValidatePairs(value[index..]); }
    }

    private static void ValidatePairs(ReadOnlySpan<char> value)
    {
        while (true)
        {
            if (value.Length < 2 || !char.IsSurrogatePair(value[0], value[1]))
            {
                throw new DatabaseTypeException(ErrorMessages.CollationNormalizeDatabaseType2);
            }
            value = value[2..];
            int index = value.IndexOfAnyInRange('\uD800', '\uDFFF');
            if (index < 0) { return; }
            value = value[index..];
        }
    }

    /// <summary>
    /// Produces the canonical text whose UTF-8 bytes define comparison and equality.
    /// Original spelling belongs in the stored value, not in an index-key tie-breaker.
    /// </summary>
    /// <param name="value">The string to transform.</param>
    /// <returns>The transformed text, or the original instance when unchanged.</returns>
    /// <exception cref="DatabaseTypeException">The text has invalid UTF-16.</exception>
    public string Normalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (this == Binary)
        {
            Validate(value);
            return value;
        }
        if (IsAscii(value))
        {
            if (!value.AsSpan().ContainsAnyInRange('A', 'Z')) { return value; }
            return string.Create(value.Length, value, static (output, input) => Ascii.ToLower(input, output, out _));
        }

        Validate(value);
        return NormalizeFolded(value, this == CaseAccentInsensitive);
    }

    private static string NormalizeFolded(string value, bool stripMarks)
    {
        Span<char> buffer = stackalloc char[128];
        var text = new FoldedText(value, stripMarks);
        int length = 0;
        bool same = true;
        do
        {
            int written = text.Write(buffer);
            same = same && value.AsSpan(length).StartsWith(buffer[..written]);
            length = checked(length + written);
            if (text.IsEmpty && length == written)
            {
                return same && length == value.Length ? value : new string(buffer[..written]);
            }
        } while (!text.IsEmpty);

        if (same && length == value.Length) { return value; }
        return string.Create(length, (value, stripMarks), static (output, state) =>
        {
            var text = new FoldedText(state.value, state.stripMarks);
            int written = text.Write(output);
            // Write reserves space for a pair. The exact length proves that a
            // single remaining code unit can only be a BMP scalar.
            if (written < output.Length) { output[written] = (char)text.Next(); }
        });
    }

    /// <summary>Produces the deterministic UTF-8 bytes used by index-backed collations.</summary>
    /// <param name="value">The string to transform.</param>
    /// <returns>The order-preserving transformed bytes.</returns>
    /// <exception cref="DatabaseTypeException">The text has invalid UTF-16.</exception>
    public byte[] GetSortKey(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (this == Binary)
        {
            if (IsAscii(value))
            {
                var bytes = new byte[value.Length];
                Ascii.FromUtf16(value, bytes, out _);
                return bytes;
            }
            Validate(value);
            return Encoding.UTF8.GetBytes(value);
        }

        int length = GetSortKeyLength(value, out bool ascii);
        var result = new byte[length];
        WriteSortKey(value, ascii, result);
        return result;
    }

    internal int GetSortKeyLength(string value, out bool ascii)
    {
        ascii = IsAscii(value);
        if (ascii) { return value.Length; }
        Validate(value);
        return this == Binary ? Encoding.UTF8.GetByteCount(value) : Transcode(value, default);
    }

    internal void WriteSortKey(string value, bool ascii, Span<byte> destination)
    {
        if (ascii)
        {
            if (this == Binary) { Ascii.FromUtf16(value, destination, out _); }
            else { Ascii.ToLower(value, destination, out _); }
        }
        else if (this == Binary) { Encoding.UTF8.GetBytes(value, destination); }
        else { Transcode(value, destination); }
    }

    private int Transcode(string value, Span<byte> destination)
    {
        Span<char> buffer = stackalloc char[128];
        var text = new FoldedText(value, this == CaseAccentInsensitive);
        int length = 0;
        while (!text.IsEmpty)
        {
            ReadOnlySpan<char> chars = buffer[..text.Write(buffer)];
            int count = destination.IsEmpty
                ? Encoding.UTF8.GetByteCount(chars)
                : Encoding.UTF8.GetBytes(chars, destination[length..]);
            length = checked(length + count);
        }
        return length;
    }

    /// <summary>
    /// Computes a string hash consistent with equality under this collation.
    /// </summary>
    /// <param name="value">The string to hash.</param>
    /// <returns>The collation-aware hash code.</returns>
    /// <exception cref="DatabaseTypeException">The string contains invalid UTF-16.</exception>
    public int GetHashCode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (this == Binary)
        {
            Validate(value);
            return CollationHash.Binary(value);
        }
        if (IsAscii(value))
        {
            if (!value.AsSpan().ContainsAnyInRange('A', 'Z')) { return CollationHash.Binary(value); }
        }
        else { Validate(value); }
        return CollationHash.Folded(value, this == CaseAccentInsensitive);
    }

    /// <inheritdoc />
    public override string ToString() => Name;
}
