using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using System.Threading;

using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlByteOrder
{
    private bool Text(ReadOnlySpan<char> text, Collation collation)
    {
        if (text.IsEmpty) { return true; }
        if (_scratch.Length - _length < text.Length + 2L)
        { Grow(_length + (long)text.Length + 2,
            text.Length >= shareAt ? _length + (long)text.Length + 18 : 0); }
        bool binary = collation == Collation.Binary;
        if (!text.Contains('\0'))
        {
            if (binary)
            {
                while (true)
                {
                    var status = Utf8.FromUtf16(text, _scratch.AsSpan(_length), out int read, out int written,
                        replaceInvalidSequences: false);
                    _length += written;
                    if (status == OperationStatus.Done) { return true; }
                    if (status != OperationStatus.DestinationTooSmall) { return false; }
                    text = text[read..];
                    Grow(_length + (long)Encoding.UTF8.GetByteCount(text) + 2);
                }
            }
            if (Ascii.IsValid(text))
            {
                Ascii.ToLower(text, _scratch.AsSpan(_length), out int copied);
                _length += copied;
                return true;
            }
        }
        return MixedText(text, collation);
    }

    private bool MixedText(ReadOnlySpan<char> text, Collation collation)
    {
        bool binary = collation == Collation.Binary;
        Span<byte> bytes = stackalloc byte[CollationUnicodeData.MaxSortKeyBytesPerRune];
        char[]? page = null;
        int pageNumber = -1;
        while (!text.IsEmpty)
        {
            int c = text[0];
            if (c < 128)
            {
                int count = c == 0 ? 0 : text.IndexOfAnyExceptInRange((char)1, (char)127);
                if (count < 0) { count = text.Length; }
                if (_scratch.Length - _length < count + 2L)
                { Grow(_length + (long)count + 2); }
                if (count == 0)
                {
                    _scratch[_length++] = 0;
                    _scratch[_length++] = 255;
                    text = text[1..];
                }
                else
                {
                    if (binary) { Ascii.FromUtf16(text[..count], _scratch.AsSpan(_length), out _); }
                    else { Ascii.ToLower(text[..count], _scratch.AsSpan(_length), out _); }
                    _length += count;
                    text = text[count..];
                }
                continue;
            }
            if (!binary && !char.IsSurrogate((char)c))
            {
                if (pageNumber != c >> 8)
                {
                    pageNumber = c >> 8;
                    page = FoldPages.Get(collation, pageNumber);
                }
                int scalar = page![c & 255];
                if (scalar != 0)
                {
                    if (_scratch.Length - _length < 3) { Grow(_length + 3L); }
                    if (scalar < 128) { _scratch[_length++] = (byte)scalar; }
                    else if (scalar < 2048)
                    {
                        _scratch[_length++] = (byte)(192 | (scalar >> 6));
                        _scratch[_length++] = (byte)(128 | (scalar & 63));
                    }
                    else { _length += new Rune(scalar).EncodeToUtf8(_scratch.AsSpan(_length)); }
                    text = text[1..];
                    continue;
                }
            }
            if (Rune.DecodeFromUtf16(text, out var rune, out int consumed) != OperationStatus.Done) { return false; }
            Escape(bytes[..CollationUnicodeData.WriteSortKey(collation, rune, bytes)]);
            text = text[consumed..];
        }
        return true;
    }

    // The two collations have independent immutable pages. Zero means that
    // this scalar needs the complete mapping (including an empty mapping).
    private static class FoldPages
    {
        private static readonly char[]?[] _pages = new char[512][];

        internal static char[] Get(Collation collation, int number)
        {
            int index = collation == Collation.CaseInsensitive ? number : number + 256;
            ref var entry = ref _pages[index];
            if (Volatile.Read(ref entry) is { } existing) { return existing; }
            var page = new char[256];
            Span<int> mapped = stackalloc int[CollationUnicodeData.MaxScalarsPerRune];
            for (int i = 0; i < page.Length; i++)
            {
                int scalar = (number << 8) + i;
                if (collation == Collation.CaseInsensitive) { scalar = CollationUnicodeData.FoldCase(scalar); }
                else
                {
                    if (CollationUnicodeData.FoldWithoutAccents(scalar, mapped) != 1) { continue; }
                    scalar = mapped[0];
                }
                if (scalar <= char.MaxValue) { page[i] = (char)scalar; }
            }
            return Interlocked.CompareExchange(ref entry, page, null) ?? page;
        }
    }

    private void Escape(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            int at = bytes.IndexOf((byte)0);
            int length = at < 0 ? bytes.Length : at;
            if (_scratch.Length - _length < length + 2L)
            { Grow(_length + (long)length + 2); }
            bytes[..length].CopyTo(_scratch.AsSpan(_length));
            _length += length;
            if (at < 0) { break; }
            _scratch[_length++] = 0;
            _scratch[_length++] = 255;
            bytes = bytes[(at + 1)..];
        }
    }

    private static void Complement(Span<byte> bytes)
    {
        if (Vector.IsHardwareAccelerated && bytes.Length >= Vector<byte>.Count)
        {
            var vectors = MemoryMarshal.Cast<byte, Vector<byte>>(bytes);
            foreach (ref var vector in vectors) { vector = ~vector; }
            bytes = bytes[(vectors.Length * Vector<byte>.Count)..];
        }
        for (int i = 0; i < bytes.Length; i++) { bytes[i] ^= 255; }
    }
}
