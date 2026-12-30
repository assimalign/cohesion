using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Assimalign.Cohesion.Database.Types.Internal;

/// <summary>
/// Hashes UTF-16 in little-endian order, four code units to a word.
/// </summary>
internal struct CollationHash
{
    private const ulong prime = 0x9e3779b185ebca87UL;
    private const int stripe = 16;
    private ulong _a, _b, _c, _d;
    private ulong _length;

    internal static int Binary(ReadOnlySpan<char> text)
    {
        CollationHash hash = default;
        hash.AddStripes(ref text);
        return hash.Finish(text);
    }

    internal static int Folded(ReadOnlySpan<char> value, bool stripMarks)
    {
        Span<char> buffer = stackalloc char[128];
        if (Ascii.ToLower(value, buffer, out int written) == System.Buffers.OperationStatus.Done)
        {
            return Binary(buffer[..written]);
        }

        CollationHash hash = default;
        var text = new FoldedText(value[written..], stripMarks);
        while (!text.IsEmpty)
        {
            written += text.Write(buffer[written..]);
            ReadOnlySpan<char> chunk = buffer[..written];
            hash.AddStripes(ref chunk);
            // Carry the partial stripe, including any part of an expansion. Padding
            // and the length belong to the entire folded stream, only at its end.
            chunk.CopyTo(buffer);
            written = chunk.Length;
        }
        return hash.Finish(buffer[..written]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Word(ReadOnlySpan<char> text)
    {
        if (BitConverter.IsLittleEndian) { return MemoryMarshal.Read<ulong>(MemoryMarshal.AsBytes(text[..4])); }
        return text[0] | (ulong)text[1] << 16 | (ulong)text[2] << 32 | (ulong)text[3] << 48;
    }

    private static ulong Add(ulong state, ulong word)
        => unchecked(BitOperations.RotateLeft(state ^ word, 27) * prime);

    // Independent lanes let the multiplications of a long text run in parallel.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddStripes(ref ReadOnlySpan<char> text)
    {
        while (text.Length >= stripe)
        {
            _a = Add(_a, Word(text));
            _b = Add(_b, Word(text[4..]));
            _c = Add(_c, Word(text[8..]));
            _d = Add(_d, Word(text[12..]));
            _length += stripe;
            text = text[stripe..];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly int Finish(ReadOnlySpan<char> tail)
    {
        ulong length = _length + (uint)tail.Length;
        ulong hash = prime;
        if (_length != 0)
        {
            hash = Add(Add(Add(Add(hash, _a), _b), _c), _d);
        }
        while (tail.Length >= 4)
        {
            hash = Add(hash, Word(tail));
            tail = tail[4..];
        }
        if (!tail.IsEmpty)
        {
            ulong last = tail[0];
            if (tail.Length >= 2) { last |= (ulong)tail[1] << 16; }
            if (tail.Length == 3) { last |= (ulong)tail[2] << 32; }
            hash = Add(hash, last);
        }

        // SplitMix64 finalizer. SQL uses successive groups of low bits for spills.
        hash ^= unchecked(length * prime);
        hash = unchecked((hash ^ (hash >> 30)) * 0xbf58476d1ce4e5b9UL);
        hash = unchecked((hash ^ (hash >> 27)) * 0x94d049bb133111ebUL);
        return unchecked((int)(hash ^ (hash >> 31)));
    }
}
