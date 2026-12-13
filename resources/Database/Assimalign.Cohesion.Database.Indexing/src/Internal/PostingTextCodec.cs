using System;
using System.Buffers.Binary;
using System.Text;

using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal static class PostingTextCodec
{
    private static readonly UTF8Encoding _utf8 = new(false, true);

    internal static IndexKey EncodeKey(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length is 0 or > PostingIndex.MaxTermLength || text.Contains('\0'))
        {
            throw new IndexException(ErrorMessages.PostingQueryKey);
        }
        try
        {
            if (_utf8.GetByteCount(text) > PostingIndex.MaxTermLength)
            {
                throw new IndexException(ErrorMessages.PostingQueryKey);
            }
            return new IndexKey(_utf8.GetBytes(text));
        }
        catch (EncoderFallbackException exception)
        {
            throw new IndexException(ErrorMessages.PostingQueryKey, exception);
        }
    }

    internal static string DecodeKey(PostingIndex index, IndexKey key)
    {
        var bytes = key.Encoded.Span;
        if (bytes.Length is 0 or > PostingIndex.MaxTermLength || bytes.Contains((byte)0))
        {
            throw index.QueryCorruption();
        }
        try
        {
            return _utf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw index.QueryCorruption();
        }
    }

    internal static byte[] EncodePositions(TextLexeme lexeme)
    {
        var payload = new byte[sizeof(ushort) * lexeme.Positions.Count];
        for (int i = 0; i < lexeme.Positions.Count; i++)
        {
            var point = lexeme.Positions[i];
            ushort word = (ushort)(point.Position | ((int)point.Weight << 14));
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(i * sizeof(ushort)), word);
        }
        return payload;
    }

    internal static TextLexeme Decode(PostingIndex index, string text, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > sizeof(ushort) * TextVector.MaxPositionsPerLexeme || (payload.Length & 1) != 0)
        {
            throw index.QueryCorruption();
        }
        var positions = new TextPosition[payload.Length / sizeof(ushort)];
        int previous = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            ushort word = BinaryPrimitives.ReadUInt16LittleEndian(payload[(i * sizeof(ushort))..]);
            int position = word & TextVector.MaxPosition;
            if (position <= previous)
            {
                throw index.QueryCorruption();
            }
            positions[i] = TextPosition.Create(position, (TextWeight)(word >> 14));
            previous = position;
        }
        return TextLexeme.Create(text, positions);
    }
}
