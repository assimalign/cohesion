using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Serializes constructor values and owns the retained text and uniqueness state of one result.</summary>
[System.Diagnostics.DebuggerDisplay("{_constructor.Name,nq}")]
internal sealed class SqlJsonConstructorWriter : IDisposable
{
    private readonly SqlJsonConstructor _constructor;
    private readonly SqlJsonPathExecution _work;
    private long _owned;
    private StringBuilder? _text;
    private HashSet<string>? _keys;
    private int _keyCapacity;
    private long _keyCapacityBytes;
    private bool _hasValues;
    private string Opening => !_constructor.IsObject ? "[" : _constructor.IsAggregate && !_constructor.IsJsonb ? "{ " : "{";
    private string Closing => !_constructor.IsObject ? "]" : _constructor.IsAggregate && !_constructor.IsJsonb ? " }" : "}";

    internal SqlJsonConstructorWriter(SqlJsonConstructor constructor, CancellationToken token)
    {
        _constructor = constructor;
        _work = SqlJsonPathExecution.ForExpression(token);
        ReserveOwned(96);
    }

    internal void AddItem(SqlValue value, int index)
    {
        _work.CheckCancellation();
        if (_constructor.AbsentOnNull && value.IsNull) { return; }
        // PostgreSQL's text aggregate starts subsequent SQL arrays on a new line.
        bool arrayOnNewLine = _constructor.IsAggregate && !_constructor.IsJsonb && value.Type == DatabaseType.Array;
        StartValue(arrayOnNewLine ? ", \n " : ", ");
        AppendValue(value, _constructor.ArgumentAt(index));
    }

    internal void AddPair(SqlValue key, SqlValue value, int index)
    {
        _work.CheckCancellation();
        var keyType = _constructor.ArgumentAt(index);
        var valueType = _constructor.ArgumentAt(index + 1);
        bool skip = _constructor.AbsentOnNull && (value.IsNull || _constructor.IsJsonb && IsJsonNull(value, valueType));
        // The text scalar constructor omits an absent pair before converting its key.
        bool skipKey = skip && !_constructor.UniqueKeys;
        if (skipKey && !_constructor.IsAggregate && !_constructor.IsJsonb) { return; }
        if (key.IsNull) { throw new SqlExecutionException("CS02097", ErrorMessages.JsonConstructorNullKey); }
        if (skipKey) { return; }

        if (keyType.Type is DatabaseType.Json or DatabaseType.JsonBinary or DatabaseType.Array ||
            key.Type is DatabaseType.JsonBinary or DatabaseType.Array)
        { throw new SqlExecutionException("CS02097", ErrorMessages.JsonConstructorKeyType); }

        object input = key.ToObject()!;
        long temporary = ConversionBytes(input, keyType);
        _work.ReserveConstructor(temporary);
        try
        {
            string name = Format(input, keyType);
            if (_constructor.UniqueKeys) { CheckUnique(name); }
            if (skip) { return; }
            StartValue();
            AppendQuoted(name);
            Append(" : ");
            AppendValue(value, valueType);
        }
        finally { _work.ReleaseConstructor(temporary); }
    }

    internal SqlValue Convert(SqlValue value)
    {
        AppendValue(value, _constructor.ArgumentAt(0));
        return Finish(withContainer: false);
    }

    internal SqlValue Finish(bool withContainer = true)
    {
        _work.CheckCancellation();
        string closing = withContainer ? Closing : "";
        if (_text is null) { Append(Opening); }
        int length = checked(_text!.Length + closing.Length);
        long temporary = 24L + 2L * length;
        _work.ReserveConstructor(temporary);
        try
        {
            // A window may read the result and then continue adding to this frame.
            string text = string.Create(length, (_text, closing), static (output, state) =>
            {
                state._text.CopyTo(0, output, state._text.Length);
                state.closing.AsSpan().CopyTo(output[state._text.Length..]);
            });
            _work.CheckCancellation();
            var target = _constructor.Result.Storage;
            long conversion = target.Type == DatabaseType.Binary ? 24L + Encoding.UTF8.GetByteCount(text)
                : target.Type == DatabaseType.Character ? 56L + 2L * Math.Max(length, target.MaxLength ?? 0)
                : target.Type == DatabaseType.String && target.MaxLength is int max && max < length ? 24L + 2L * max : 0;
            _work.ReserveConstructor(conversion);
            temporary += conversion;
            return target.Type switch
            {
                DatabaseType.JsonBinary => SqlValue.FromObject(SqlJsonbValue.Normalize(text, _work, _work.CancellationToken)),
                DatabaseType.Binary => SqlValue.FromBinary(Encoding.UTF8.GetBytes(text)),
                DatabaseType.Character or DatabaseType.String => SqlValue.FromObject(SqlCastConverter.ApplyModifiers(text, target, isExplicit: true)),
                _ => SqlValue.FromString(text),
            };
        }
        finally { _work.ReleaseConstructor(temporary); }
    }

    private static bool IsJsonNull(SqlValue value, SqlJsonConstructor.Argument type) => value.ToObject() switch
    {
        SqlJsonbValue jsonb => jsonb.Text.AsSpan().SequenceEqual("null"u8),
        string json when type.Type == DatabaseType.Json => json.AsSpan().Trim().SequenceEqual("null"),
        _ => false,
    };

    private void StartValue(string separator = ", ")
    {
        if (_hasValues) { Append(separator); }
        else if (_text is null) { Append(Opening); }
        _hasValues = true;
    }

    private void CheckUnique(string name)
    {
        if (_keys?.Contains(name) == true)
        {
            throw new SqlExecutionException("CS02098",
                string.Format(CultureInfo.InvariantCulture, ErrorMessages.JsonConstructorDuplicateKey, name));
        }

        if (_keys is null) { ReserveOwned(64); _keys = new HashSet<string>(StringComparer.Ordinal); }
        if (_keys.Count == _keyCapacity)
        {
            int requested = Math.Max(4, checked(_keyCapacity * 2));
            // Cover the entries and buckets including prime rounding and rehash overlap.
            long newCapacityBytes = 64L * requested;
            ReserveOwned(newCapacityBytes);
            _keyCapacity = _keys.EnsureCapacity(requested);
            _work.ReleaseConstructor(_keyCapacityBytes);
            _owned -= _keyCapacityBytes;
            _keyCapacityBytes = newCapacityBytes;
        }
        ReserveOwned(24L + 2L * name.Length);
        _keys.Add(name);
    }

    private void AppendValue(SqlValue value, SqlJsonConstructor.Argument type)
    {
        if (value.IsNull) { Append("null"); return; }
        object input = value.ToObject()!;
        if (input is SqlArray array) { AppendArray(array); return; }
        if (type.Type == DatabaseType.Json && input is string json) { Append(json); return; }

        long temporary = ConversionBytes(input, type);
        _work.ReserveConstructor(temporary);
        try
        {
            if (input is SqlJsonbValue jsonb) { Append(jsonb.ToString()); return; }
            string text = Format(input, type);
            if (value.Type is DatabaseType.Boolean or DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64 or DatabaseType.Decimal ||
                input is float real && float.IsFinite(real) || input is double number && double.IsFinite(number))
            { Append(text); }
            else { AppendQuoted(text); }
        }
        finally { _work.ReleaseConstructor(temporary); }
    }

    private void AppendArray(SqlArray array)
    {
        var element = new SqlJsonConstructor.Argument(array.Element.Type, array.Element.Scale);
        Append("[");
        for (int index = 0; index < array.Values.Length; index++)
        {
            _work.CheckCancellation();
            if (index != 0) { Append(","); }
            AppendValue(SqlValue.FromObject(array.Values[index]), element);
        }
        Append("]");
    }

    private static long ConversionBytes(object value, SqlJsonConstructor.Argument type) => value switch
    {
        string or SqlCharacter => 0,
        SqlJsonbValue jsonb => 24L + 2L * jsonb.Text.Length,
        byte[] binary => 64L + 8L * binary.Length,
        _ => 192L + 2L * (type.Scale ?? 0),
    };

    private static string Format(object value, SqlJsonConstructor.Argument type) => value switch
    {
        SqlCharacter character => character.Value,
        bool boolean => boolean ? "true" : "false",
        decimal number when type.Scale is int scale => number.ToString("F" + scale.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
        float real => FloatingPoint(real.ToString("R", CultureInfo.InvariantCulture), 6),
        double number => FloatingPoint(number.ToString("R", CultureInfo.InvariantCulture), 15),
        DateTime timestamp => timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset instant => instant.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        _ => SqlCastText.Format(value),
    };

    private static string FloatingPoint(string shortest, int scientificThreshold)
    {
        if (shortest is "NaN" or "Infinity" or "-Infinity" or "0" or "-0") { return shortest; }
        int exponentAt = shortest.IndexOf('E');
        int exponent = exponentAt < 0 ? 0 : int.Parse(shortest.AsSpan(exponentAt + 1), CultureInfo.InvariantCulture);
        string sign = shortest[0] == '-' ? "-" : "";
        var mantissa = shortest.AsSpan(sign.Length, (exponentAt < 0 ? shortest.Length : exponentAt) - sign.Length);
        int dot = mantissa.IndexOf('.');
        int whole = exponent + (dot < 0 ? mantissa.Length : dot);
        string digits = mantissa.ToString().Replace(".", "", StringComparison.Ordinal);
        string significant = digits.TrimStart('0');
        whole -= digits.Length - significant.Length;
        if (whole is > -4 && whole <= scientificThreshold)
        {
            if (exponentAt < 0) { return shortest; }
            return sign + (whole <= 0 ? "0." + new string('0', -whole) + significant
                : whole >= significant.Length ? significant + new string('0', whole - significant.Length) : significant.Insert(whole, "."));
        }
        significant = significant.TrimEnd('0');
        int power = whole - 1;
        return sign + (significant.Length == 1 ? significant : significant.Insert(1, ".")) +
            (power < 0 ? "e-" : "e+") + Math.Abs(power).ToString("D2", CultureInfo.InvariantCulture);
    }

    private void AppendQuoted(string value)
    {
        Append("\"");
        int start = 0;
        Span<char> unicode = stackalloc char[6];
        unicode[0] = '\\';
        unicode[1] = 'u';
        for (int index = 0; index < value.Length; index++)
        {
            if ((index & 1023) == 0) { _work.CheckCancellation(); }
            char character = value[index];
            if (char.IsSurrogate(character))
            {
                if (!char.IsHighSurrogate(character) || index + 1 == value.Length || !char.IsLowSurrogate(value[index + 1]))
                { throw new SqlExecutionException("CS02078", ErrorMessages.JsonInputInvalid); }
                index++;
                continue;
            }
            string? escape = SqlJsonSerialization.ShortEscape(character);
            if (escape is null && character >= ' ') { continue; }
            Append(value.AsSpan(start, index - start));
            if (escape is not null) { Append(escape); }
            else
            {
                ((int)character).TryFormat(unicode[2..], out _, "x4", CultureInfo.InvariantCulture);
                Append(unicode);
            }
            start = index + 1;
        }
        Append(value.AsSpan(start));
        Append("\"");
    }

    private void Append(ReadOnlySpan<char> characters)
    {
        if (_text is null) { ReserveOwned(104); _text = new StringBuilder(); }
        int available = _text.Capacity - _text.Length;
        if (characters.Length > available)
        {
            // StringBuilder keeps the old chunk and grows by at least the incoming
            // size or up to 8,000 characters of its previous capacity.
            int size = Math.Max(characters.Length - available, Math.Min(_text.Capacity, 8000));
            ReserveOwned(48L + ((24L + 2L * size + 7L) & ~7L));
        }
        _text.Append(characters);
    }

    private void ReserveOwned(long bytes)
    {
        _work.ReserveConstructor(bytes);
        _owned += bytes;
    }

    public void Dispose()
    {
        _text = null;
        _keys = null;
        _work.ReleaseConstructor(_owned);
        _owned = 0;
    }
}
