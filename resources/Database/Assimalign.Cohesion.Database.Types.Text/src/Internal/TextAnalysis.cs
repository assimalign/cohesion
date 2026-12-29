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
        Collation collation = descriptor.FoldAccents ? Collation.CaseAccentInsensitive : Collation.CaseInsensitive;
        string lexeme = collation.Normalize(new string(token));
        if (descriptor.Name == "english" && bytes <= 1000 && !token.ContainsAnyInRange('0', '9'))
        {
            return EnglishStopWords.Contains(lexeme) ? string.Empty : Porter2Stemmer.Stem(lexeme);
        }

        return lexeme;
    }
}
