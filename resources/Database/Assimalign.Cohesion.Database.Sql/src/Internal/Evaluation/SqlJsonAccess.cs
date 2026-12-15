using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Validated, statement-local JSON reading. No document or borrowed element escapes its owner.</summary>
internal static class SqlJsonAccess
{
    private static readonly UTF8Encoding _utf8 = new(false, true);
    private static readonly DatabaseTypeInfo _integer = new(DatabaseType.Decimal, scale: 0);
    // Invalid input is an ordinary FALSE result for IS JSON; cache our exception text.
    private static readonly string _invalidJsonText = ErrorMessages.CastJsonText;

    internal static bool IsOperator(SqlBinaryOperator op) => op is SqlBinaryOperator.JsonAccess or SqlBinaryOperator.JsonTextAccess;

    internal static DatabaseType ResultType(SqlBinaryOperator op, DatabaseType source)
        => op == SqlBinaryOperator.JsonTextAccess ? DatabaseType.String
            : source == DatabaseType.JsonBinary ? DatabaseType.JsonBinary : DatabaseType.Json;

    // The same strict Unicode and depth checks apply to both JSON storage types.
    internal static JsonDocument Read(object value)
    {
        if (value is SqlJsonbValue jsonb) { value = jsonb.Text; }
        if (value is not (string or byte[] or SqlCharacter)) { throw Signature(); }
        try
        {
            var options = new JsonDocumentOptions { MaxDepth = 128 };
            if (value is byte[] binary)
            {
                _ = _utf8.GetCharCount(binary);
                return JsonDocument.Parse(binary, options);
            }
            string text = value is SqlCharacter character ? character.Text : (string)value;
            _ = _utf8.GetByteCount(text);
            // JsonDocument owns pooled UTF-8 input for text. Preserve strict admission
            // without allocating a fresh document-sized byte array per extraction.
            return JsonDocument.Parse(text, options);
        }
        catch (Exception exception) when (exception is JsonException or EncoderFallbackException or DecoderFallbackException)
        { throw new FormatException(_invalidJsonText, exception); }
    }

    internal static Action? ValidationObserved { get; set; }

    internal static void Validate(object value)
    {
        ValidationObserved?.Invoke();
        using var document = ReadChecked(value);
    }

    internal static JsonDocument ReadChecked(object value)
    {
        try { return Read(value); }
        catch (FormatException exception) { throw new SqlExecutionException("CS02078", ErrorMessages.JsonInputInvalid, exception); }
    }

    internal static object? Extract(object value, object selector, DatabaseType source, bool asText)
    {
        // Unbound reader entry point for the oracle/allocation probes. Bound SQL
        // evaluation calls Select with the overload fixed on SqlBoundJsonStep.
        if (selector is not (string or SqlCharacter or short or int)) { throw Signature(); }
        return Extract(value, selector, source, asText, selector is short or int);
    }

    internal static object? Extract(object value, object selector, DatabaseType source, bool asText, bool isIndex)
    {
        if (source == DatabaseType.JsonBinary) { value = SqlJsonbValue.Normalize(value); }
        using var document = ReadExtraction(value);
        var selected = Select(document.RootElement, selector, isIndex, asText);
        return selected is null ? null : Serialize(selected.Value, source, asText);
    }

    internal static JsonDocument ReadExtraction(object value)
    {
        if (value is SqlJsonbValue jsonb) { value = jsonb.Text; }
        if (value is not (string or byte[])) { throw Signature(); }
        var document = ReadChecked(value);
        // PostgreSQL get_worker uses need_escapes=true even for a missing member
        // (jsonfuncs.c:1105-1116). Invalid surrogate escapes and \u0000 therefore
        // fail extraction wherever they occur. Plain IS JSON checks syntax. WITH UNIQUE
        // KEYS also needs decoded names and strings.
        try
        {
            if (value is string input ? input.Contains('\\') : ((byte[])value).AsSpan().Contains((byte)'\\'))
            {
                bool valid = value is string text ? IsDecodable(text, []) : IsDecodable([], (byte[])value);
                if (!valid) { throw new SqlExecutionException("CS02078", ErrorMessages.JsonInputInvalid); }
            }
            return document;
        }
        catch { document.Dispose(); throw; } // This method owns the DOM until it returns.
    }

    // JSON operators consume expression results directly, outside the function ABI.
    internal static string TextInput(object value, string expression) => value switch
    {
        string text => text,
        SqlCharacter character => character.Text,
        SqlEnumValue label => throw SqlEnumOperations.UnexpectedResult(expression, label, SqlType.Text),
        _ => throw Signature(),
    };

    internal static JsonElement? Select(JsonElement container, object selector, bool isIndex, bool asText)
    {
        JsonElement selected;
        if (!isIndex)
        {
            string name = TextInput(selector, asText ? "->>" : "->");
            // TryGetProperty follows PostgreSQL's last duplicate member wins rule.
            if (container.ValueKind != JsonValueKind.Object) { return null; }
            try
            {
                // Empty objects can skip lookup transcoding; validate their selectors too.
                _ = _utf8.GetByteCount(name);
                if (!container.TryGetProperty(name, out selected)) { return null; }
            }
            catch (ArgumentException exception) { throw new SqlExecutionException("CS02078", ErrorMessages.JsonInputInvalid, exception); }
        }
        else
        {
            if (container.ValueKind != JsonValueKind.Array) { return null; }
            int index = Convert.ToInt32(selector, CultureInfo.InvariantCulture);
            int count = container.GetArrayLength();
            // Addition cannot overflow, including int.MinValue; never negate the index.
            if (index < 0) { index += count; }
            if (index < 0 || index >= count) { return null; }
            selected = container[index];
        }

        return selected;
    }

    internal static object? Serialize(JsonElement selected, DatabaseType source, bool asText)
    {
        if (asText)
        {
            if (selected.ValueKind == JsonValueKind.Null) { return null; }
            try { return selected.ValueKind == JsonValueKind.String ? selected.GetString() : selected.GetRawText(); }
            catch (InvalidOperationException exception) { throw new SqlExecutionException("CS02078", ErrorMessages.JsonInputInvalid, exception); }
        }
        string raw = selected.GetRawText();
        return source == DatabaseType.JsonBinary ? SqlJsonbValue.FromCanonical(_utf8.GetBytes(raw)) : raw;
    }

    private static bool IsDecodable(ReadOnlySpan<char> text, ReadOnlySpan<byte> bytes)
    {
        // The reader admitted syntax and literal UTF encoding. Inspect the
        // escape spelling directly so unselected strings never need decoding into
        // document-sized managed strings. Both property names and values participate.
        int length = Math.Max(text.Length, bytes.Length);
        for (int index = 0; index < length; index++)
        {
            if (Unit(text, bytes, index) != '\\' || Unit(text, bytes, ++index) != 'u') { continue; }
            int scalar = Hex(text, bytes, index + 1);
            index += 4;
            if (scalar == 0 || scalar is >= 0xDC00 and <= 0xDFFF)
            { return false; }
            if (scalar is >= 0xD800 and <= 0xDBFF)
            {
                if (index + 6 >= length || Unit(text, bytes, index + 1) != '\\' || Unit(text, bytes, index + 2) != 'u' ||
                    Hex(text, bytes, index + 3) is < 0xDC00 or > 0xDFFF)
                { return false; }
                index += 6;
            }
        }
        return true;

        static int Unit(ReadOnlySpan<char> text, ReadOnlySpan<byte> bytes, int index) => text.IsEmpty ? bytes[index] : text[index];
        static int Hex(ReadOnlySpan<char> text, ReadOnlySpan<byte> bytes, int start)
        {
            int value = 0;
            for (int index = start; index < start + 4; index++)
            {
                int digit = Unit(text, bytes, index);
                value = value * 16 + (digit <= '9' ? digit - '0' : (digit | 0x20) - 'a' + 10);
            }
            return value;
        }
    }

    internal static bool IsJson(object value, SqlJsonKind kind, bool withUniqueKeys = false)
    {
        if (value is SqlJsonbValue jsonb)
        {
            // Canonical JSONB starts with the root token, and every object is already unique.
            byte first = jsonb.Text[0];
            return kind switch
            {
                SqlJsonKind.Array => first == (byte)'[',
                SqlJsonKind.Object => first == (byte)'{',
                SqlJsonKind.Scalar => first != (byte)'[' && first != (byte)'{',
                _ => true,
            };
        }
        if (withUniqueKeys) { return IsJsonWithUniqueKeys(value, kind); }
        try
        {
            using var document = Read(value);
            return kind switch
            {
                SqlJsonKind.Array => document.RootElement.ValueKind == JsonValueKind.Array,
                SqlJsonKind.Object => document.RootElement.ValueKind == JsonValueKind.Object,
                SqlJsonKind.Scalar => document.RootElement.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object),
                _ => true,
            };
        }
        catch (FormatException) { return false; }
    }

    // PostgreSQL json_validate requests decoded escapes for every token when checking keys.
    // Only sets belonging to currently open objects are retained; arrays need no set.
    private static bool IsJsonWithUniqueKeys(object value, SqlJsonKind kind)
    {
        try
        {
            string text = TextInput(value, "IS JSON");
            var reader = new Utf8JsonReader(_utf8.GetBytes(text), new JsonReaderOptions { MaxDepth = 128 });
            if (!reader.Read()) { return false; }
            bool matches = kind switch
            {
                SqlJsonKind.Object => reader.TokenType == JsonTokenType.StartObject,
                SqlJsonKind.Array => reader.TokenType == JsonTokenType.StartArray,
                SqlJsonKind.Scalar => reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray),
                _ => true,
            };
            if (!matches) { return false; }
            Stack<HashSet<string>>? objects = null;
            do
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        (objects ??= new()).Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        objects!.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        if (reader.ValueIsEscaped && !IsDecodable([], reader.ValueSpan)) { return false; }
                        if (!objects!.Peek().Add(reader.GetString()!)) { return false; }
                        break;
                    case JsonTokenType.String:
                        if (reader.ValueIsEscaped && !IsDecodable([], reader.ValueSpan)) { return false; }
                        break;
                }
            }
            while (reader.Read());
            return true;
        }
        catch (Exception exception) when (exception is JsonException or EncoderFallbackException)
        { return false; }
    }

    // PostgreSQL jsonb.c:1819-2006: only a JSON number converts to a SQL number,
    // only a JSON Boolean to BOOLEAN, and JSON null becomes SQL NULL. The owner's
    // JSON extension uses the identical rule. Text CAST keeps PostgreSQL's JSON serialization.
    internal static object? Scalar(object value, DatabaseTypeInfo target)
    {
        using var document = ReadChecked(value);
        var scalar = document.RootElement;
        if (scalar.ValueKind == JsonValueKind.Null) { return null; }
        if (target.Type == DatabaseType.Boolean && scalar.ValueKind is JsonValueKind.True or JsonValueKind.False)
        { return scalar.GetBoolean(); }
        if (target.Type == DatabaseType.Boolean || scalar.ValueKind != JsonValueKind.Number)
        {
            throw new SqlExecutionException("CS02079", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.JsonScalarKindInvalid, scalar.ValueKind, SqlType.NameOf(target.Type)));
        }
        string number = scalar.GetRawText();
        try
        {
            // numeric_int2/int4/int8 round ties away from zero before checking range.
            if (target.Type == DatabaseType.Decimal) { return SqlCastConverter.ParseNumericText(number, target, allowLiteralSyntax: true); }
            // PostgreSQL converts through NUMERIC, whose zero has a positive sign
            // (numeric.c:4576-4611,4675-4715,11871-11875), even for JSON -0.
            if (target.Type == DatabaseType.Float32)
            { float real = SqlStandardCasts.ParseReal(number); return real == 0 ? 0f : real; }
            if (target.Type == DatabaseType.Float64)
            { double floating = SqlStandardCasts.ParseFloat(number); return floating == 0 ? 0d : floating; }
            decimal integer = SqlCastConverter.ParseNumericText(number, _integer, allowLiteralSyntax: true);
            if (target.Type == DatabaseType.Int8) { return checked((sbyte)integer); }
            if (target.Type == DatabaseType.Int16) { return checked((short)integer); }
            if (target.Type == DatabaseType.Int32) { return checked((int)integer); }
            return checked((long)integer);
        }
        catch (OverflowException exception) { throw SqlEvaluationException.NumericValueOutOfRange(exception.Message, exception); }
    }

    internal static SqlPlanningException Signature(Location? location = null)
        => new("CS01067", ErrorMessages.JsonSignatureInvalid, location);
}
