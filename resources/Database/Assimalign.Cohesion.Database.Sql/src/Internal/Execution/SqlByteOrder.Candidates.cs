using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlByteOrder
{
    // A candidate follows every retained row on an equal key. A decisive
    // smaller component still needs the rest of its key for future comparisons.
    internal bool EncodeCandidate(object?[] keys, out bool winner, long budget = 0)
    {
        PendingComplete = false;
        winner = false;
        if (_count == 0) { return true; }
        if (_ordinals is null) { EnsureHeap(); }
        if (Outputs is not null)
        {
            winner = Compare(BorrowedRecord(-1), At(0)) < 0;
            return true;
        }
        var head = _columns![0];
        if (keys.Length == 1 && head.Type == DatabaseType.Int32)
        {
            if (!Encode(keys, budget: budget)) { return false; }
            // The first eight bytes hold the whole key of one integer.
            winner = PrefixRecord(-1).High < At(0).High;
            return true;
        }
        if (keys[0] is string { Length: > 0 } textKey && head.Type == DatabaseType.String &&
            _enumNames is null && LosesOnFirstLetter(textKey[0], head, At(0).High)) { return true; }
        return CompareCandidate(keys, out winner, budget);
    }

    private bool CompareCandidate(object?[] keys, out bool winner, long budget)
    {
        var columns = _columns!;
        winner = false;
        _length = 0;
        StartKey();
        var root = At(0);
        Span<byte> first = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(first, root.High);
        BinaryPrimitives.WriteUInt64BigEndian(first[8..], root.Low);
        var reader = new KeyReader(first, this, root.Tail);
        int result = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            var key = columns[i];
            object? value = keys[i];
            int start = _length;
            if (result == 0 && key.Type is DatabaseType.String or DatabaseType.Json or DatabaseType.Character
                && value is string or SqlCharacter)
            {
                var segments = Sharing;
                if (segments is { ReferenceBytes: > 0 } && Reuse(segments, i, value))
                {
                    int segment = segments.Parts[segments.Count - 1].Offset;
                    result = reader.Compare(_scratch.AsSpan(start, 16));
                    if (result == 0)
                    {
                        int size = _length - start - 16;
                        if (reader.Segment == segment) { reader.Skip(size); }
                        else { result = reader.Compare(Stored(segment + segmentHeader + 16)[..size]); }
                    }
                }
                else
                {
                    if (_enumNames?[i] is { Length: > 0 }) { return false; }
                    if (key.Type == DatabaseType.String)
                    {
                        if (i < 32) { _textColumns |= 1u << i; }
                        else { EnumNames()[i] = string.Empty; }
                    }
                    string text = value is string raw ? raw : ((SqlCharacter)value).Text;
                    if (!CandidateText(text, key, ref reader, out result)) { return false; }
                    if (result <= 0 && _length - start >= shareAt) { Share(i, value, start, budget); }
                }
            }
            else
            {
                if (!EncodeColumn(i, key.Type, value, key, budget))
                {
                    if (ExactNumber(value, key.Type) is not { } exact) { return false; }
                    _length = start;
                    if (!Component(i, key.Type, exact, key, element: false)) { return false; }
                }
                if (result == 0)
                {
                    if (_length - start >= shareAt) { ExpandPending(); }
                    result = reader.Compare(_scratch.AsSpan(start, _length - start));
                }
            }
            if (result > 0) { return true; }
        }
        winner = result < 0;
        PendingComplete = true;
        return true;
    }

    // A short first scalar often decides the prefix on its own. A mapping
    // to zero or several letters needs the complete text encoder.
    private static bool LosesOnFirstLetter(char first, SqlBoundOrdering key, ulong high)
    {
        var collation = key.Collation.Resolve(null);
        if (collation is null || char.IsSurrogate(first)) { return false; }
        int c = first;
        if (collation != Collation.Binary)
        {
            c = c < 128 ? CollationUnicodeData.FoldAscii(c) : FoldPages.Get(collation, c >> 8)[c & 255];
            if (c == 0) { return false; }
        }
        if (c >= 2048) { return false; }
        int root = (int)(high >> 48) ^ (key.IsDescending ? 65535 : 0);
        int result = c < 128 ? c + 2 - (root >> 8)
            : (((194 + (c >> 6)) << 8) | 128 | (c & 63)) - root;
        return key.IsDescending ? result < 0 : result > 0;
    }

    private bool CandidateText(ReadOnlySpan<char> text, SqlBoundOrdering key, ref KeyReader reader, out int result)
    {
        result = 0;
        var collation = key.Collation.Resolve(null);
        if (collation is null) { return false; }
        int start = _length;
        int step = Math.Max(1, 16 - start);
        while (!text.IsEmpty)
        {
            int count = result < 0 ? text.Length : Math.Min(text.Length, step);
            if (count < text.Length && char.IsHighSurrogate(text[count - 1])) { count++; }
            int before = _length;
            if (!Text(text[..count], collation)) { return false; }
            text = text[count..];
            step = 64;
            if (_length == before) { continue; }
            if (before == start) { _scratch[start] += 2; }
            var bytes = _scratch.AsSpan(before, _length - before);
            if (key.IsDescending) { Complement(bytes); }
            if (result == 0)
            {
                result = reader.Compare(bytes);
                if (result > 0) { return true; }
            }
        }
        if (_scratch.Length - _length < 2) { Grow(_length + 2L); }
        int end = _length;
        if (start == end) { _scratch[_length++] = key.IsDescending ? (byte)254 : (byte)1; }
        else
        {
            byte marker = key.IsDescending ? (byte)255 : (byte)0;
            _scratch[_length++] = marker;
            _scratch[_length++] = marker;
        }
        if (result == 0) { result = reader.Compare(_scratch.AsSpan(end, _length - end)); }
        return true;
    }

    private static int ComparePendingTail(ref TailReader reader, ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            if (reader.Length == 0) { return 1; }
            int count = Math.Min(reader.Length, bytes.Length);
            int result = bytes[..count].SequenceCompareTo(reader.Bytes[..count]);
            if (result != 0) { return result; }
            reader.Advance(count);
            bytes = bytes[count..];
        }
        return 0;
    }
}
