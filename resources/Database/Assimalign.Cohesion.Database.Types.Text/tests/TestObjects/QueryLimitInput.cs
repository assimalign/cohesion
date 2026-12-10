using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

internal static class QueryLimitInput
{
    // Interpret only the fixed input recipes archived by Generate-TextQueryOracle.ps1.
    // This never evaluates SQL or needs a database. Invalid fixture syntax fails the test.
    internal static string Expand(string expression)
    {
        int offset = 0;
        string result = Concatenate(expression, ref offset);
        if (offset != expression.Length)
        {
            throw new FormatException(expression);
        }

        return result;
    }

    internal static string DecodeResult(string encoded) =>
        Regex.Replace(encoded, @"~~|~([0-9]+):(.)", match => match.Value == "~~" ? "~"
            : new string(match.Groups[2].Value[0], int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)),
            RegexOptions.CultureInvariant);

    private static string Concatenate(string expression, ref int offset)
    {
        string first = Atom(expression, ref offset);
        if (!Consume(expression, ref offset, " || "))
        {
            return first;
        }

        var result = new StringBuilder(first);
        do
        {
            result.Append(Atom(expression, ref offset));
        } while (Consume(expression, ref offset, " || "));

        return result.ToString();
    }

    private static string Atom(string expression, ref int offset)
    {
        if (Consume(expression, ref offset, "'"))
        {
            int end = expression.IndexOf('\'', offset);
            string literal = expression[offset..end];
            offset = end + 1;
            return literal;
        }

        if (Consume(expression, ref offset, "repeat("))
        {
            string word = Concatenate(expression, ref offset);
            Require(expression, ref offset, ", ");
            int count = Integer(expression, ref offset);
            Require(expression, ref offset, ")");
            var result = new StringBuilder(word.Length * count);
            result.Insert(0, word, count);
            return result.ToString();
        }

        if (Consume(expression, ref offset, "chr("))
        {
            int scalar = Integer(expression, ref offset);
            Require(expression, ref offset, ")");
            return char.ConvertFromUtf32(scalar);
        }

        Require(expression, ref offset, "rtrim(");
        string body = Concatenate(expression, ref offset);
        Require(expression, ref offset, ")");
        return body.TrimEnd(' ');
    }

    private static int Integer(string expression, ref int offset)
    {
        int start = offset;
        while (offset < expression.Length && char.IsAsciiDigit(expression[offset]))
        {
            offset++;
        }

        return int.Parse(expression.AsSpan(start, offset - start), CultureInfo.InvariantCulture);
    }

    private static void Require(string expression, ref int offset, string token)
    {
        if (!Consume(expression, ref offset, token))
        {
            throw new FormatException(expression);
        }
    }

    private static bool Consume(string expression, ref int offset, string token)
    {
        if (!expression.AsSpan(offset).StartsWith(token, StringComparison.Ordinal))
        {
            return false;
        }

        offset += token.Length;
        return true;
    }
}
