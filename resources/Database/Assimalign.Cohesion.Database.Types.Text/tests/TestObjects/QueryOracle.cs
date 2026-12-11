using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

internal static class QueryOracle
{
    internal static IEnumerable<string?[]> Read(string filename)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestObjects", filename);
        foreach (string line in File.ReadLines(path).Skip(1))
        {
            yield return Array.ConvertAll(line.Split('\t'), Decode);
        }
    }

    private static string? Decode(string field)
    {
        if (field == @"\N") { return null; }
        int escape = field.IndexOf('\\');
        if (escape < 0) { return field; }
        var decoded = new StringBuilder(field.Length);
        decoded.Append(field, 0, escape);
        for (int i = escape; i < field.Length; i++)
        {
            if (field[i] != '\\') { decoded.Append(field[i]); continue; }
            decoded.Append(field[++i] switch
            {
                '\\' => '\\',
                't' => '\t',
                'n' => '\n',
                'r' => '\r',
                _ => throw new FormatException("Unexpected escape in oracle field."),
            });
        }

        return decoded.ToString();
    }

    // Reads the tsvector input notation used by the checked-in fixtures only.
    // Quoting, escaped punctuation and control characters belong to the lexeme.
    internal static TextVector Vector(string literal)
    {
        var lexemes = new List<TextLexeme>();
        int cursor = 0;
        while (cursor < literal.Length)
        {
            if (char.IsWhiteSpace(literal[cursor])) { cursor++; continue; }
            string word = Lexeme(literal, ref cursor);
            var positions = new List<TextPosition>();
            if (cursor < literal.Length && literal[cursor] == ':')
            {
                do
                {
                    int start = ++cursor;
                    while (cursor < literal.Length && char.IsAsciiDigit(literal[cursor])) { cursor++; }
                    int number = int.Parse(literal.AsSpan(start, cursor - start), NumberStyles.None, CultureInfo.InvariantCulture);
                    TextWeight weight = TextWeight.D;
                    if (cursor < literal.Length && literal[cursor] is >= 'A' and <= 'D')
                    {
                        weight = (TextWeight)('D' - literal[cursor++]);
                    }

                    positions.Add(TextPosition.Create(number, weight));
                }
                while (cursor < literal.Length && literal[cursor] == ',');
            }

            if (cursor < literal.Length && !char.IsWhiteSpace(literal[cursor]))
            {
                throw new FormatException("Expected a separator in the fixture vector.");
            }

            lexemes.Add(TextLexeme.Create(word, positions));
        }

        return TextVector.Create(lexemes);
    }

    private static string Lexeme(string text, ref int cursor)
    {
        bool quoted = text[cursor] == '\'';
        if (quoted) { cursor++; }
        var word = new StringBuilder();
        while (cursor < text.Length)
        {
            char c = text[cursor];
            if (!quoted && (char.IsWhiteSpace(c) || c == ':')) { break; }
            cursor++;
            if (quoted && c == '\'')
            {
                if (cursor == text.Length || text[cursor] != '\'') { return word.ToString(); }
                cursor++;
            }
            else if (c == '\\')
            {
                c = text[cursor++];
            }

            word.Append(c);
        }

        if (quoted) { throw new FormatException("Unterminated quoted lexeme in the fixture vector."); }
        return word.ToString();
    }
}
