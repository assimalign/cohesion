using System;
using System.Buffers;
using System.Text;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

internal static class TextAnalysis
{
    // Stream surviving tokens in document order. Vectors coalesce repeated
    // positions, whereas queries must retain every occurrence at a position.
    internal static bool Next(TextAnalyzerDescriptor descriptor, ReadOnlySpan<char> text,
        ref int offset, ref int position, out string lexeme)
    {
        while (offset < text.Length)
        {
            int start = -1, bytes = 0, end = offset;
            while (offset < text.Length)
            {
                if (Rune.DecodeFromUtf16(text[offset..], out Rune rune, out int consumed) != OperationStatus.Done)
                {
                    throw new TextException(TextErrorCode.InvalidUnicode, ErrorMessages.InvalidUnicode);
                }

                int previous = offset;
                offset += consumed;
                if (TextUnicodeData.IsLetterOrDigit(rune.Value) || (start >= 0 && TextUnicodeData.IsContinuation(rune.Value)))
                {
                    if (start < 0)
                    {
                        start = previous;
                    }

                    bytes = Math.Min(TextVector.MaxLexemeBytes, bytes + rune.Utf8SequenceLength);
                    end = offset;
                }
                else if (start >= 0)
                {
                    break;
                }
            }

            if (start >= 0 && bytes < TextVector.MaxLexemeBytes)
            {
                position = Math.Min(position + 1, TextVector.MaxPosition);
                lexeme = Normalize(descriptor, text[start..end], bytes);
                if (lexeme.Length > 0 && TextValidation.Utf8Length(lexeme) <= TextVector.MaxLexemeBytes)
                {
                    return true;
                }
            }
        }

        lexeme = string.Empty;
        return false;
    }

    private static string Normalize(TextAnalyzerDescriptor descriptor, ReadOnlySpan<char> token, int bytes)
    {
        bool ascii = true, foldedAscii = true, asciiDigit = false;
        foreach (char c in token)
        {
            asciiDigit |= c is >= '0' and <= '9';
            ascii &= c <= 0x7f;
            foldedAscii &= c <= 0x7f && c is not (>= 'A' and <= 'Z');
        }

        // ASCII has no canonical accents. Already-folded ASCII is an identity in
        // Types' pinned tables; all other casing still goes through those tables.
        string lexeme = new(token);
        if (!foldedAscii)
        {
            Collation collation = descriptor.FoldAccents && !ascii ? Collation.CaseAccentInsensitive : Collation.CaseInsensitive;
            lexeme = collation.Normalize(lexeme);
        }

        if (descriptor.Name == "english" && !asciiDigit && bytes <= 1000)
        {
            return EnglishStopWords.Contains(lexeme) ? string.Empty : Porter2Stemmer.Stem(lexeme);
        }

        return lexeme;
    }
}
