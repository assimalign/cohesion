using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Keep the logical element identity even for an empty array, and keep CHAR
// and JSONB in the same representation as an ordinary SQL scalar until delivery.
internal sealed class SqlArray
{
    internal const string InvalidCode = "CS02096";
    internal const int MaximumCount = ArrayElements.MaximumCount;

    public DatabaseTypeInfo Element { get; }
    public object?[] Values { get; }
    public long Size { get; }

    private SqlArray(DatabaseTypeInfo element, object?[] values, long size)
    {
        Element = element;
        Values = values;
        Size = size;
    }

    internal static SqlArray FromParameter(Array value)
    {
        var element = ArrayElements.Identify(value);
        if (element == DatabaseType.Null) { throw Invalid(); }
        return Create(new DatabaseTypeInfo(element), (IList)value);
    }

    internal static SqlArray ConvertTo(object value, DatabaseTypeInfo target, bool explicitCast)
    {
        var element = target.ElementType!;
        if (value is SqlCharacter text) { value = text.Text; }
        if (value is string input) { return Create(element, Parse(input), explicitCast); }
        if (value is not SqlArray array) { throw Invalid(); }
        return Create(element, array.Values, explicitCast);
    }

    internal static SqlArray Create(DatabaseTypeInfo element, IList input, bool explicitCast = false,
        SqlBoundCast? conversion = null, CancellationToken cancellationToken = default, bool isStored = false)
    {
        CheckCount(input.Count);
        long size = 96 + 8L * input.Count;
        CheckSize(size);
        var column = new SqlCatalogColumn("element", element);
        var values = new object?[input.Count];
        for (int i = 0; i < values.Length; i++)
        {
            object? value = input[i];
            if (value is null) { continue; }
            if (value is SqlArray) { throw Invalid(); }
            if (element.Type == DatabaseType.Character && element.MaxLength is int length)
            {
                CheckSize(size + 32 + 2L * length);
            }
            if (conversion is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                value = SqlCastConverter.Convert(value, conversion, cancellationToken);
            }
            else if (value is string text)
            {
                value = element.Type switch
                {
                    DatabaseType.Boolean => ParseBoolean(text.Trim()),
                    DatabaseType.Binary => ParseBinary(text),
                    _ => value,
                };
            }
            values[i] = SqlPlanExecutor.CoerceForColumn(value, column, explicitCast);
            if (values[i] is byte[] bytes) { values[i] = bytes.Clone(); }
            size += SqlHashJoinTable.ValueBytes(values[i]);
            CheckSize(size);
        }
        return new SqlArray(element, values, size);

        // The array of a stored row is working memory like the row's other values. A full sort
        // may not refuse it.
        void CheckSize(long bytes) { if (!isStored) { SqlJsonPathExecution.CheckArraySize(bytes); } }
    }

    private static bool ParseBoolean(string text)
    {
        if (text.Length != 0)
        {
            if ("true".StartsWith(text, StringComparison.OrdinalIgnoreCase) || "yes".StartsWith(text, StringComparison.OrdinalIgnoreCase)
                || text.Equals("on", StringComparison.OrdinalIgnoreCase) || text == "1") { return true; }
            if ("false".StartsWith(text, StringComparison.OrdinalIgnoreCase) || "no".StartsWith(text, StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("of", StringComparison.OrdinalIgnoreCase) && "off".StartsWith(text, StringComparison.OrdinalIgnoreCase)
                || text == "0") { return false; }
        }
        throw Invalid();
    }

    private static byte[] ParseBinary(string text)
    {
        try
        {
            if (text.StartsWith("\\x", StringComparison.Ordinal)) { return SqlCastText.ParseBinary(text); }
            var bytes = new List<byte>();
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\\') { continue; }
                bytes.AddRange(Encoding.UTF8.GetBytes(text[start..i]));
                if (++i == text.Length) { throw Invalid(); }
                if (text[i] == '\\') { bytes.Add(92); }
                else
                {
                    if (i + 2 >= text.Length || text[i] is < '0' or > '3' ||
                        text[i + 1] is < '0' or > '7' || text[i + 2] is < '0' or > '7') { throw Invalid(); }
                    bytes.Add(Convert.ToByte(text.Substring(i, 3), 8));
                    i += 2;
                }
                start = i + 1;
            }
            bytes.AddRange(Encoding.UTF8.GetBytes(text[start..]));
            return bytes.ToArray();
        }
        catch (FormatException) { throw Invalid(); }
    }

    internal static void CheckCount(int count)
    {
        if (count > MaximumCount) { throw new SqlExecutionException("CK02007", ErrorMessages.ArrayCount); }
    }

    internal static SqlExecutionException Invalid() => new(InvalidCode, ErrorMessages.InvalidArray);

    private static bool Space(char c) => c is ' ' or '\t' or '\n' or '\r' or '\v' or '\f';

    private static List<object?> Parse(string input)
    {
        var items = new List<object?>();
        int pos = 0;
        SkipSpace();
        if (pos == input.Length || input[pos++] != '{') { throw Invalid(); }
        SkipSpace();
        var value = new StringBuilder();
        if (pos < input.Length && input[pos] != '}')
        {
            while (true)
            {
                CheckCount(items.Count + 1);
                SkipSpace();
                if (pos == input.Length) { throw Invalid(); }
                bool quoted = input[pos] == '"';
                if (quoted) { pos++; }
                bool escaped = false;
                int keep = 0;
                value.Clear();
                while (pos < input.Length)
                {
                    char c = input[pos];
                    if (quoted ? c == '"' : c is ',' or '}') { break; }
                    pos++;
                    if (c == '\\')
                    {
                        if (pos == input.Length) { throw Invalid(); }
                        escaped = true;
                        value.Append(input[pos++]);
                        keep = value.Length;
                    }
                    else
                    {
                        if (!quoted && c is '{' or '"') { throw Invalid(); }
                        value.Append(c);
                        if (quoted || !Space(c)) { keep = value.Length; }
                    }
                }
                if (quoted)
                {
                    if (pos == input.Length) { throw Invalid(); }
                    pos++;
                    SkipSpace();
                }
                else if (keep == 0) { throw Invalid(); }
                string token = value.ToString(0, keep);
                items.Add(!quoted && !escaped && token.Equals("NULL", StringComparison.OrdinalIgnoreCase) ? null : token);
                if (pos == input.Length || input[pos] != ',') { break; }
                pos++;
            }
        }
        if (pos == input.Length || input[pos++] != '}') { throw Invalid(); }
        SkipSpace();
        if (pos != input.Length) { throw Invalid(); }
        return items;

        void SkipSpace()
        {
            while (pos < input.Length && Space(input[pos])) { pos++; }
        }
    }

    internal Array ToClr()
    {
        var result = ArrayElements.Create(Element.Type, Values.Length);
        for (int i = 0; i < Values.Length; i++)
        {
            result[i] = Values[i] switch
            {
                SqlCharacter text => text.Value,
                SqlJsonbValue json => (byte[])json.Text.Clone(),
                byte[] binary => (byte[])binary.Clone(),
                var scalar => scalar,
            };
        }
        return (Array)result;
    }

    internal string Format()
    {
        var result = new StringBuilder("{");
        for (int i = 0; i < Values.Length; i++)
        {
            if (i > 0) { result.Append(','); }
            if (Values[i] is not { } value) { result.Append("NULL"); continue; }
            string text = FormatElement(value);
            bool quote = text.Length == 0 || text.Equals("NULL", StringComparison.OrdinalIgnoreCase)
                || text.AsSpan().ContainsAny("{},\"\\ \t\r\n\v\f");
            if (quote) { result.Append('"'); }
            foreach (char c in text)
            {
                if (c is '"' or '\\') { result.Append('\\'); }
                result.Append(c);
            }
            if (quote) { result.Append('"'); }
        }
        return result.Append('}').ToString();
    }

    internal string FormatElement(object value) => value switch
    {
        bool flag => flag ? "t" : "f",
        SqlCharacter character => character.Value,
        SqlJsonbValue json => Encoding.UTF8.GetString(json.Text),
        DateTimeOffset instant => SqlCastText.Format(instant.UtcDateTime) + "+00",
        float or double => FormatFloat(value),
        decimal number when Element.Scale is int scale => number.ToString("F" + scale, CultureInfo.InvariantCulture),
        _ => SqlCastText.Format(value),
    };

    // Operands already hold row values. Reusing their immutable elements avoids
    // a second payload allocation. Delivery takes the usual binary snapshots.
    internal static SqlArray FromResult(DatabaseTypeInfo element, object?[] values, long size)
        => new(element, values, size);

    private static string FormatFloat(object value)
    {
        string text = SqlCastText.Format(value);
        if (text.Contains('E')) { return text.Replace('E', 'e'); }
        // PostgreSQL switches to scientific notation two places sooner
        // than the CLR round-trip formatter for large integral values.
        int start = text[0] == '-' ? 1 : 0;
        int point = text.IndexOf('.');
        int exponent = (point < 0 ? text.Length : point) - start - 1;
        if (exponent < (value is float ? 6 : 15) || !char.IsAsciiDigit(text[start])) { return text; }
        string digits = text[start..].Replace(".", "", StringComparison.Ordinal).TrimEnd('0');
        string mantissa = digits.Length == 1 ? digits : digits.Insert(1, ".");
        return text[..start] + mantissa + "e+" + exponent.ToString("D2", CultureInfo.InvariantCulture);
    }

    internal static int CompareElements(object left, object right, Collation? collation)
        => IsNaN(left) ? IsNaN(right) ? 0 : 1 : IsNaN(right) ? -1 : SqlValueComparer.Compare(left, right, collation);

    private static bool IsNaN(object value) => value is double.NaN or float.NaN;

    internal int Compare(SqlArray other, Collation? collation)
    {
        if (Element.Type != other.Element.Type) { throw Invalid(); }
        for (int i = 0; i < Math.Min(Values.Length, other.Values.Length); i++)
        {
            object? left = Values[i], right = other.Values[i];
            int comparison = left is null ? right is null ? 0 : 1
                : right is null ? -1
                : CompareElements(left, right, collation);
            if (comparison != 0) { return comparison; }
        }
        return Values.Length.CompareTo(other.Values.Length);
    }

    internal int Hash(Collation collation)
    {
        var hash = new HashCode();
        hash.Add(Element.Type);
        foreach (object? value in Values) { hash.Add(SqlValueComparer.GetHashCode(value, collation)); }
        return hash.ToHashCode();
    }
}
