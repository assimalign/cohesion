using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Containment and top-level existence over admitted JSONB values.
/// </summary>
internal static class SqlJsonbOperators
{
    internal static bool IsContainmentOrExistence(SqlBinaryOperator op) => op is
        SqlBinaryOperator.Contains or SqlBinaryOperator.ContainedBy
        or SqlBinaryOperator.JsonExists or SqlBinaryOperator.JsonExistsAny or SqlBinaryOperator.JsonExistsAll;

    internal static bool UsesKeys(SqlBinaryOperator op) => op is SqlBinaryOperator.JsonExistsAny or SqlBinaryOperator.JsonExistsAll;

    internal static string Text(SqlBinaryOperator op) => op switch
    {
        SqlBinaryOperator.Contains => "@>",
        SqlBinaryOperator.ContainedBy => "<@",
        SqlBinaryOperator.JsonExists => "?",
        SqlBinaryOperator.JsonExistsAny => "?|",
        SqlBinaryOperator.JsonExistsAll => "?&",
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    internal static SqlExecutionException InvalidOperands(SqlBinaryOperator op, Location? location)
    {
        string message = op switch
        {
            SqlBinaryOperator.JsonExists => ErrorMessages.JsonbExistsOperands,
            SqlBinaryOperator.JsonExistsAny or SqlBinaryOperator.JsonExistsAll => ErrorMessages.JsonbKeyArrayOperands,
            _ => ErrorMessages.JsonbContainmentOperands,
        };
        return new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode,
            string.Format(CultureInfo.CurrentCulture, message, Text(op))).At(location);
    }

    internal static bool Evaluate(SqlBinaryOperator op, object left, object right, Location? location, SqlJsonPathExecution work)
    {
        if (left is not SqlJsonbValue json || (op == SqlBinaryOperator.JsonExists
            ? right is not (string or SqlCharacter) : right is not SqlJsonbValue &&
                !(UsesKeys(op) && right is SqlArray { Element.Type: DatabaseType.String or DatabaseType.Character })))
        { throw InvalidOperands(op, location); }

        using var evaluation = work.BeginEvaluation();
        long reserved = work.Reserved;
        try
        {
            using var first = Read(json, work);
            if (op == SqlBinaryOperator.JsonExists)
            {
                string key = right is SqlCharacter character ? character.Text : (string)right;
                // NameEquals and ValueEquals may transcode a UTF-16 key to UTF-8.
                work.Reserve(128L + 4L * key.Length);
                return Exists(first.RootElement, key, work);
            }

            if (right is SqlArray keys)
            {
                bool all = op == SqlBinaryOperator.JsonExistsAll;
                foreach (var value in keys.Values)
                {
                    work.Visit();
                    if (value is null) { continue; }
                    string key = value is SqlCharacter character ? character.Text : (string)value;
                    long keyReserved = work.Reserved;
                    work.Reserve(128L + 4L * key.Length);
                    bool exists = Exists(first.RootElement, key, work);
                    work.ReleaseTo(keyReserved);
                    if (exists != all) { return exists; }
                }
                return all;
            }

            using var second = Read((SqlJsonbValue)right, work);
            return op switch
            {
                SqlBinaryOperator.Contains => ContainsRoot(first.RootElement, second.RootElement, work),
                SqlBinaryOperator.ContainedBy => ContainsRoot(second.RootElement, first.RootElement, work),
                _ => ExistsMany(first.RootElement, second.RootElement, op, location, work),
            };
        }
        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Start is null)
        { throw failure.At(location); }
        finally { work.ReleaseTo(reserved); }
    }

    private static JsonDocument Read(SqlJsonbValue value, SqlJsonPathExecution work)
    {
        work.Visit(TextWork(value.Text.Length));
        work.Reserve(256L + 16L * value.Text.Length);
        return SqlJsonAccess.ReadChecked(value);
    }

    // PostgreSQL represents a root scalar as a pseudo-array. Comparing a real
    // array to that wrapper checks immediate scalar elements at the root only.
    private static bool ContainsRoot(JsonElement left, JsonElement right, SqlJsonPathExecution work)
        => left.ValueKind == JsonValueKind.Array && right.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object)
            ? ContainsElement(left, right, work) : Contains(left, right, work);

    private static bool Contains(JsonElement left, JsonElement right, SqlJsonPathExecution work)
    {
        // Every recursive call descends one level in both admitted documents.
        work.Visit();
        if (left.ValueKind != right.ValueKind) { return false; }
        switch (right.ValueKind)
        {
            case JsonValueKind.Object:
                return ContainsObject(left, right, work);
            case JsonValueKind.Array:
                foreach (var item in right.EnumerateArray())
                {
                    work.Visit();
                    if (!ContainsElement(left, item, work)) { return false; }
                }
                return true;
            case JsonValueKind.Number:
                var firstNumber = JsonMarshal.GetRawUtf8Value(left);
                var secondNumber = JsonMarshal.GetRawUtf8Value(right);
                work.Visit(TextWork(firstNumber.Length + (long)secondNumber.Length));
                return WithoutScale(firstNumber).SequenceEqual(WithoutScale(secondNumber));
            case JsonValueKind.String:
                var firstText = JsonMarshal.GetRawUtf8Value(left);
                var secondText = JsonMarshal.GetRawUtf8Value(right);
                work.Visit(TextWork(firstText.Length + (long)secondText.Length));
                // Canonical escaping gives the same bytes for equal decoded strings.
                return firstText.SequenceEqual(secondText);
            default:
                return true; // Null, true and false have distinct kinds.
        }
    }

    private static bool ContainsElement(JsonElement array, JsonElement item, SqlJsonPathExecution work)
    {
        foreach (var candidate in array.EnumerateArray())
        {
            if (Contains(candidate, item, work)) { return true; }
        }
        return false;
    }

    private static bool ContainsObject(JsonElement left, JsonElement right, SqlJsonPathExecution work)
    {
        if (left.GetPropertyCount() < right.GetPropertyCount()) { return false; }
        // Canonical objects have unique keys ordered by decoded UTF-8 length and bytes.
        var candidates = left.EnumerateObject();
        foreach (var required in right.EnumerateObject())
        {
            bool matched = false;
            while (candidates.MoveNext())
            {
                var candidate = candidates.Current;
                int order = CompareNames(candidate, required, work);
                if (order > 0) { return false; }
                if (order < 0) { continue; }
                matched = Contains(candidate.Value, required.Value, work);
                break;
            }
            if (!matched) { return false; }
        }
        return true;
    }

    private static int CompareNames(JsonProperty left, JsonProperty right, SqlJsonPathExecution work)
    {
        var first = JsonMarshal.GetRawUtf8PropertyName(left);
        var second = JsonMarshal.GetRawUtf8PropertyName(right);
        long length = first.Length + (long)second.Length;
        work.Visit(TextWork(length));
        if (!first.Contains((byte)'\\') && !second.Contains((byte)'\\'))
        {
            int order = first.Length.CompareTo(second.Length);
            return order == 0 ? first.SequenceCompareTo(second) : order;
        }

        long reserved = work.Reserved;
        work.Reserve(128L + 8L * length);
        try
        {
            string firstName = left.Name, secondName = right.Name;
            int order = Encoding.UTF8.GetByteCount(firstName).CompareTo(Encoding.UTF8.GetByteCount(secondName));
            return order == 0 ? SqlJsonSerialization.CompareCodePoints(firstName, secondName) : order;
        }
        finally { work.ReleaseTo(reserved); }
    }

    // Normalization already removed exponents, integer leading zeros and negative zero.
    private static ReadOnlySpan<byte> WithoutScale(ReadOnlySpan<byte> number)
    {
        int point = number.IndexOf((byte)'.');
        if (point < 0) { return number; }
        int length = number.TrimEnd((byte)'0').Length;
        return number[..(length == point + 1 ? point : length)];
    }

    private static bool Exists(JsonElement document, string key, SqlJsonPathExecution work)
    {
        switch (document.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in document.EnumerateObject())
                {
                    work.Visit(TextWork(JsonMarshal.GetRawUtf8PropertyName(property).Length + (long)key.Length));
                    if (property.NameEquals(key)) { return true; }
                }
                return false;
            case JsonValueKind.Array:
                foreach (var item in document.EnumerateArray())
                {
                    work.Visit();
                    if (item.ValueKind == JsonValueKind.String && StringEquals(item, key, work)) { return true; }
                }
                return false;
            case JsonValueKind.String:
                return StringEquals(document, key, work);
            default:
                return false;
        }
    }

    private static bool StringEquals(JsonElement item, string key, SqlJsonPathExecution work)
    {
        work.Visit(TextWork(JsonMarshal.GetRawUtf8Value(item).Length + (long)key.Length));
        return item.ValueEquals(key);
    }

    private static bool ExistsMany(JsonElement document, JsonElement keys, SqlBinaryOperator op, Location? location, SqlJsonPathExecution work)
    {
        if (keys.ValueKind != JsonValueKind.Array) { throw InvalidOperands(op, location); }
        bool all = op == SqlBinaryOperator.JsonExistsAll;
        bool result = all;
        foreach (var key in keys.EnumerateArray())
        {
            work.Visit();
            if (key.ValueKind == JsonValueKind.Null) { continue; }
            if (key.ValueKind != JsonValueKind.String) { throw InvalidOperands(op, location); }
            // Validate the full array even after a match or miss decides its result.
            if (result == all)
            {
                int length = JsonMarshal.GetRawUtf8Value(key).Length;
                work.Visit(TextWork(length));
                long reserved = work.Reserved;
                work.Reserve(128L + 8L * length);
                try { result = Exists(document, key.GetString()!, work); }
                finally { work.ReleaseTo(reserved); }
            }
        }
        return result;
    }

    private static long TextWork(long length) => 1 + length / 64;
}
