using System;
using System.Globalization;
using System.Text;
using System.Text.Json;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlJsonPath
{
    /// <summary>A value bound once by a SQL/JSON PASSING clause.</summary>
    internal sealed class Variable
    {
        private readonly object? _value;
        private readonly DatabaseType _type;
        private readonly int? _decimalScale;
        private readonly Location? _location;
        private Item? _item;

        internal Variable(object? value, DatabaseType type, int? decimalScale, Location? location)
        { _value = value; _type = type; _decimalScale = decimalScale; _location = location; }

        internal Item GetItem(SqlJsonPathExecution work, ObjectOrigins? origins)
        {
            if (_item is { } item) { return item; }
            long mark = work.Reserved;
            try
            {
                item = Convert(work, origins);
                _item = item;
                work.RetainSince(mark);
                return item;
            }
            catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code is "CS02078" or "CS02084")
            { throw new SqlExecutionException("CS02093", ErrorMessages.JsonPathVariableType, failure, _location); }
            finally { work.ReleaseTo(mark); }
        }

        private Item Convert(SqlJsonPathExecution work, ObjectOrigins? origins)
        {
            if (_value is null) { return new Item(Node.Null.Literal); }
            if (_value is bool flag) { return new Item(flag ? Node.True.Literal : Node.False.Literal); }
            if (_type is DatabaseType.Json or DatabaseType.JsonBinary || _value is SqlJsonbValue)
            {
                object input = _value is SqlJsonbValue jsonb ? jsonb.Text : _value;
                work.Reserve(input is byte[] bytes ? 8L * bytes.Length + 256 : 16L * ((string)input).Length + 256);
                using var document = SqlJsonAccess.ReadExtraction(input);
                SqlJsonSerialization.ValidateInput(input, document.RootElement, work);
                var value = document.RootElement.Clone();
                return origins is null ? new Item(value) : origins.NewBase(value, work);
            }
            work.Reserve(128);
            switch (_value)
            {
                case string text: return String(text, work);
                case decimal number when _decimalScale is int scale:
                    work.Reserve(128L + 8L * scale);
                    return new Item(JsonElement.Parse(number.ToString("F" + scale.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)));
                case sbyte or short or int or long or decimal:
                    return new Item(JsonElement.Parse(SqlCastText.Format(_value)));
                case float number when float.IsFinite(number):
                    return new Item(JsonElement.Parse(number.ToString("G6", CultureInfo.InvariantCulture)));
                case double number when double.IsFinite(number):
                    return new Item(JsonElement.Parse(number.ToString("G15", CultureInfo.InvariantCulture)));
                case DateOnly or TimeOnly:
                    return new Item(StringItem(SqlCastText.Format(_value)), _value);
                case DateTime timestamp:
                    return new Item(StringItem(timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)), _value);
                case DateTimeOffset instant:
                    return new Item(StringItem(instant.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture)), _value);
                case Guid or TimeSpan:
                    return String(SqlCastText.Format(_value), work);
                case byte[] bytes:
                    work.Reserve(4L * bytes.Length + 24);
                    return String(SqlCastText.Format(bytes), work);
                default:
                    throw new SqlExecutionException("CS02093", ErrorMessages.JsonPathVariableType, location: _location);
            }
        }

        private Item String(string text, SqlJsonPathExecution work)
        {
            work.Visit(1 + (text.Length + 63L) / 64);
            work.Reserve(128L + 16L * text.Length);
            for (int index = 0; index < text.Length;)
            {
                if (text[index] == '\0' || !Rune.TryGetRuneAt(text, index, out var rune))
                { throw new SqlExecutionException("CS02093", ErrorMessages.JsonPathVariableType, location: _location); }
                index += rune.Utf16SequenceLength;
            }
            return new Item(StringItem(text));
        }
    }

    internal static string TemporalOutput(object value, DatabaseType target)
    {
        if (value is SqlJsonPathDateTime pathValue) { return pathValue.FormatForValue(target); }
        if (value is DateTimeOffset instant)
        {
            // SQL text uses PostgreSQL's short UTC offset. The engine's
            // timestamp input grammar expects a colon and the minute field.
            return target == DatabaseType.DateTimeOffset ? SqlCastText.Format(instant.ToUniversalTime())
                : instant.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + "+00";
        }
        return SqlCastText.Format(value);
    }
}
