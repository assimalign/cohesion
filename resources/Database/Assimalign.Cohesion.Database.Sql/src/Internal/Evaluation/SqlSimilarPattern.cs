using System.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Converts SIMILAR TO to ARE before the ordinary regex parser admits it.</summary>
internal static class SqlSimilarPattern
{
    internal static void ValidateEscape(string escape)
    {
        if (escape.Length != 0 && (!Rune.TryGetRuneAt(escape, 0, out var scalar) || scalar.Utf16SequenceLength != escape.Length))
        {
            throw new SqlPlanningException("CS02034", ErrorMessages.SimilarEscapeInvalid);
        }
    }

    internal static string Translate(string pattern, string escape)
    {
        ValidateEscape(escape);
        int escapeValue = escape.Length == 0 ? -1 : Rune.GetRuneAt(escape, 0).Value;
        // PostgreSQL similar_escape_internal: the pattern has three independently
        // grouped parts when escape-double-quotes occur. Preserve the grouping
        // and repetition spellings before the ARE parser removes capture policy.
        var result = new StringBuilder("^(?:");
        int bracketDepth = 0, classPosition = 0, separators = 0;
        bool escaped = false;
        for (int index = 0; index < pattern.Length;)
        {
            if (!Rune.TryGetRuneAt(pattern, index, out var rune)) { throw SqlRegexPattern.Invalid(); }
            index += rune.Utf16SequenceLength;
            int value = rune.Value;
            // PostgreSQL's multibyte escape path copies a multibyte scalar
            // without advancing charclass_pos, even at the start of a bracket.
            if (escapeValue > 127 && !rune.IsAscii)
            {
                if (escaped) { result.Append('\\').Append(rune); escaped = false; }
                else if (value == escapeValue) { escaped = true; }
                else { result.Append(rune); }
                continue;
            }
            if (escaped)
            {
                if (value == '"' && bracketDepth == 0)
                {
                    if (++separators > 2) { throw SqlRegexPattern.Invalid(); }
                    result.Append(separators == 1 ? "){1,1}?(" : "){1,1}(?:");
                }
                else
                {
                    result.Append('\\').Append(rune);
                    classPosition = 3;
                }
                escaped = false;
            }
            else if (value == escapeValue) { escaped = true; }
            else if (bracketDepth > 0)
            {
                if (value == '\\') { result.Append('\\'); }
                result.Append(rune);
                if (value == ']' && classPosition > 2) { bracketDepth--; }
                else if (value == '[') { bracketDepth++; classPosition = 3; }
                else if (value == '^') { classPosition++; }
                else { classPosition = 3; }
            }
            else
            {
                switch (value)
                {
                    case '[': result.Append('['); bracketDepth = 1; classPosition = 1; break;
                    case '%': result.Append(".*"); break;
                    case '_': result.Append('.'); break;
                    case '(': result.Append("(?:"); break;
                    case '\\' or '.' or '^' or '$': result.Append('\\').Append(rune); break;
                    default: result.Append(rune); break;
                }
            }
        }
        // PostgreSQL discards an unmatched trailing SQL escape character.
        return result.Append(")$").ToString();
    }
}
