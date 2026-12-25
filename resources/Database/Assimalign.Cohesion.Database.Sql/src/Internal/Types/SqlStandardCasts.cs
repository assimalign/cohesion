using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The SQL engine's built-in casts: entries of the cast registry, registered through the same
/// <see cref="SqlTypeCollection.AddCast"/>
/// an application calls (phase E3), so <c>CAST</c> runs the engine's conversions exactly as it runs
/// an application's.
/// </summary>
/// <remarks>
/// Entries convert storage values; CAST applies target modifiers and domain checks afterwards.
/// Exact numeric widenings are implicit, narrowings and output to character types assignment,
/// and text input explicit. JSON/JSONB pairs are assignment casts. Literal text uses SqlLiteralText's strict
/// grammar, shared by TIME/INTERVAL assignment; SqlTemporalText retains DATE and timestamp assignment acceptance.
/// </remarks>
internal static class SqlStandardCasts
{
    private static readonly SqlCast[] _casts = Create();
    private static readonly SqlCast[] _elementCasts = CreateElementCasts();

    // A CAST of a text or a DOUBLE to NUMERIC asks for every row whether its cast is built in.
    private static readonly HashSet<SqlCast> _builtIns = [.. _casts, .. _elementCasts];

    /// <summary>Registers the built-in casts through the public registration path.</summary>
    /// <param name="types">The collection.</param>
    internal static void Register(SqlTypeCollection types)
    {
        foreach (var cast in _casts)
        {
            types.AddCast(cast);
        }
    }

    /// <summary>Whether a cast instance is one of the built-ins.</summary>
    /// <param name="cast">The cast.</param>
    /// <returns><see langword="true"/> for a standard cast.</returns>
    internal static bool Contains(SqlCast cast) => _builtIns.Contains(cast);

    // REL_16_15 pg_cast.dat has explicit bool/int4 casts and numeric
    // extraction from jsonb only. Keep scalar registry behavior unchanged.
    internal static SqlCast? ElementCast(DatabaseType source, DatabaseType target, SqlCast? registered)
    {
        if (registered is not null && !Contains(registered)) { return registered; }
        if (source == DatabaseType.Json && target is not (DatabaseType.String or DatabaseType.Character or DatabaseType.JsonBinary))
        { return null; }
        foreach (var conversion in _elementCasts)
        {
            if (conversion.Source.Storage.Type == source && conversion.Target.Storage.Type == target)
            { return conversion; }
        }
        return registered;
    }

    private static SqlCast[] CreateElementCasts()
    {
        var conversions = new List<SqlCast>
        {
            SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer, static value => value ? 1 : 0, SqlCastContext.Explicit),
            SqlCast.Create<int, bool>(SqlType.Integer, SqlType.Boolean, static value => value != 0, SqlCastContext.Explicit),
        };
        foreach (var cast in _casts)
        {
            if (cast.Source.Storage.Type is DatabaseType.Decimal or DatabaseType.Float32 or DatabaseType.Float64 &&
                cast.Target.Storage.Type is DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64)
            {
                conversions.Add(new SqlCast(cast.Source, cast.Target, cast.Context, value => cast.Apply(RoundForInteger(value))));
            }
            else if (cast.Source.Storage.Type == DatabaseType.Boolean && cast.Target.Storage.Type is DatabaseType.String or DatabaseType.Character)
            {
                conversions.Add(new SqlCast(cast.Source, cast.Target, cast.Context, static value => (bool)value ? "true" : "false"));
            }
        }
        return conversions.ToArray();
    }

    /// <summary>Built-in implicit casts at an alternative boundary; unknown literals use input casts too.</summary>
    internal static SqlCast?[] AlternativeCasts(DatabaseType target, bool unknown)
    {
        var casts = new SqlCast?[(int)DatabaseType.Geography + 1];
        foreach (var cast in _casts)
        {
            if (cast.Target.Storage.Type == target && (cast.Context == SqlCastContext.Implicit
                || unknown && cast.Source.Storage.Type == DatabaseType.String))
            { casts[(int)cast.Source.Storage.Type] = cast; }
        }
        return casts;
    }

    private static SqlCastContext Context(SqlType source, SqlType target)
        => SqlBuiltInCastRules.AutomaticContext(source.Storage.Type, target.Storage.Type,
            SqlCastContext.Implicit, SqlCastContext.Assignment, SqlCastContext.Explicit);

    private static SqlCast Cast<TSource, TTarget>(SqlType source, SqlType target, Func<TSource, TTarget> convert)
        => SqlCast.Create(source, target, convert, Context(source, target));

    private static SqlCast Cast(SqlType source, SqlType target, Func<object, object?> convert)
        => new(source, target, Context(source, target), convert);

    private static SqlCast[] Create() =>
    [
        Cast(SqlType.Text, SqlType.Geometry, static value => SqlSpatial.Input(value, DatabaseType.Geometry)),
        Cast(SqlType.Text, SqlType.Geography, static value => SqlSpatial.Input(value, DatabaseType.Geography)),
        Cast(SqlType.Binary, SqlType.Geometry, static value => SqlSpatial.Input(value, DatabaseType.Geometry)),
        Cast(SqlType.Binary, SqlType.Geography, static value => SqlSpatial.Input(value, DatabaseType.Geography)),
        Cast(SqlType.Geometry, SqlType.Geography, static value => SqlSpatial.Input(value, DatabaseType.Geography)),
        Cast(SqlType.Geography, SqlType.Geometry, static value => ((DatabaseGeography)value).Geometry),
        Cast(SqlType.Geometry, SqlType.Binary, static value => ((DatabaseGeometry)value).ToWkb(true)),
        Cast(SqlType.Geography, SqlType.Binary, static value => ((DatabaseGeography)value).ToWkb(true)),
        Cast(SqlType.Geometry, SqlType.Text, static value => ((DatabaseGeometry)value).ToWkt(true)),
        Cast(SqlType.Geography, SqlType.Text, static value => ((DatabaseGeography)value).ToWkt(true)),

        // PostgreSQL pg_cast.dat:318-325: bpchar -> text strips, text -> bpchar pads
        // only when the target modifier is applied (varchar shares the text identity here).
        Cast<string, string>(SqlType.Character, SqlType.Text, static value => value.TrimEnd(' ')),
        Cast<string, string>(SqlType.Text, SqlType.Character, static value => value),

        // To text: PostgreSQL's I/O conversions to a string type are assignment casts.
        Cast<bool, string>(SqlType.Boolean, SqlType.Text, static value => value ? "TRUE" : "FALSE"),
        Cast<sbyte, string>(SqlType.TinyInt, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture)),
        Cast<short, string>(SqlType.SmallInt, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture)),
        Cast<int, string>(SqlType.Integer, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture)),
        Cast<long, string>(SqlType.BigInt, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture)),
        Cast<decimal, string>(SqlType.Numeric, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture)),

        Cast<float, string>(SqlType.Real, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<float, string>(SqlType.Real, SqlType.Character, static value => SqlCastText.Format(value)),
        Cast<double, string>(SqlType.Double, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<double, string>(SqlType.Double, SqlType.Character, static value => SqlCastText.Format(value)),
        Cast<DateOnly, string>(SqlType.Date, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<DateOnly, string>(SqlType.Date, SqlType.Character, static value => SqlCastText.Format(value)),
        Cast<TimeOnly, string>(SqlType.Time, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<TimeOnly, string>(SqlType.Time, SqlType.Character, static value => SqlCastText.Format(value)),
        Cast<DateTime, string>(SqlType.Timestamp, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<DateTime, string>(SqlType.Timestamp, SqlType.Character, static value => SqlCastText.Format(value)),
        Cast<DateTimeOffset, string>(SqlType.TimestampTz, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<DateTimeOffset, string>(SqlType.TimestampTz, SqlType.Character, static value => SqlCastText.Format(value)),
        Cast<TimeSpan, string>(SqlType.Interval, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<TimeSpan, string>(SqlType.Interval, SqlType.Character, static value => SqlCastText.Format(value)),
        Cast<Guid, string>(SqlType.Uuid, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<Guid, string>(SqlType.Uuid, SqlType.Character, static value => SqlCastText.Format(value)),
        Cast<byte[], string>(SqlType.Binary, SqlType.Text, static value => SqlCastText.Format(value)),
        Cast<byte[], string>(SqlType.Binary, SqlType.Character, static value => SqlCastText.Format(value)),

        // From text: explicit only.
        Cast<string, bool>(SqlType.Text, SqlType.Boolean, static text => bool.TryParse(text.Trim(), out bool parsed)
            ? parsed
            : throw new InvalidCastException(ErrorMessages.SqlStandardCastsCreateInvalidCast)),
        Cast<string, sbyte>(SqlType.Text, SqlType.TinyInt, static text => checked((sbyte)Whole(SqlCastConverter.ParseExactDecimal(text)))),
        Cast<string, short>(SqlType.Text, SqlType.SmallInt, static text => checked((short)Whole(SqlCastConverter.ParseExactDecimal(text)))),
        Cast<string, int>(SqlType.Text, SqlType.Integer, static text => checked((int)Whole(SqlCastConverter.ParseExactDecimal(text)))),
        Cast<string, long>(SqlType.Text, SqlType.BigInt, static text => checked((long)Whole(SqlCastConverter.ParseExactDecimal(text)))),
        Cast<string, decimal>(SqlType.Text, SqlType.Numeric, static text => SqlCastConverter.ParseExactDecimal(text)),
        Cast<string, float>(SqlType.Text, SqlType.Real, static text => ParseReal(text)),
        Cast<string, double>(SqlType.Text, SqlType.Double, static text => ParseFloat(text)),
        Cast<string, DateOnly>(SqlType.Text, SqlType.Date, static text => SqlTemporalText.ParseDate(text.Trim())),
        Cast<string, TimeOnly>(SqlType.Text, SqlType.Time, static text => SqlTemporalText.ParseTime(text)),
        Cast<string, DateTime>(SqlType.Text, SqlType.Timestamp, static text => SqlTemporalText.ParseTimestamp(text.Trim())),
        Cast<string, DateTimeOffset>(SqlType.Text, SqlType.TimestampTz, static text => SqlTemporalText.ParseTimestampWithTimeZone(text.Trim())),
        Cast<string, TimeSpan>(SqlType.Text, SqlType.Interval, static text => SqlTemporalText.ParseInterval(text)),
        Cast<string, Guid>(SqlType.Text, SqlType.Uuid, static text => Guid.Parse(text.Trim())),

        Cast<string, byte[]>(SqlType.Text, SqlType.Binary, static text => SqlCastText.ParseBinary(text)),
        Cast(SqlType.Text, SqlType.Json, static value => SqlCastText.ValidateJson(SqlCastText.CharacterInput(value))),
        Cast(SqlType.Text, SqlType.Jsonb, SqlCastText.ParseJsonb),
        Cast<string, byte[]>(SqlType.Character, SqlType.Binary, static text => SqlCastText.ParseBinary(text)),
        Cast(SqlType.Character, SqlType.Json, static value => SqlCastText.ValidateJson(SqlCastText.CharacterInput(value))),
        Cast(SqlType.Character, SqlType.Jsonb, SqlCastText.ParseJsonb),
        Cast(SqlType.Json, SqlType.Boolean, static value => SqlJsonAccess.Scalar(value, SqlType.Boolean.Storage)),
        Cast(SqlType.Json, SqlType.TinyInt, static value => SqlJsonAccess.Scalar(value, SqlType.TinyInt.Storage)),
        Cast(SqlType.Json, SqlType.SmallInt, static value => SqlJsonAccess.Scalar(value, SqlType.SmallInt.Storage)),
        Cast(SqlType.Json, SqlType.Integer, static value => SqlJsonAccess.Scalar(value, SqlType.Integer.Storage)),
        Cast(SqlType.Json, SqlType.BigInt, static value => SqlJsonAccess.Scalar(value, SqlType.BigInt.Storage)),
        Cast(SqlType.Json, SqlType.Numeric, static value => SqlJsonAccess.Scalar(value, SqlType.Numeric.Storage)),
        Cast(SqlType.Json, SqlType.Real, static value => SqlJsonAccess.Scalar(value, SqlType.Real.Storage)),
        Cast(SqlType.Json, SqlType.Double, static value => SqlJsonAccess.Scalar(value, SqlType.Double.Storage)),
        Cast(SqlType.Jsonb, SqlType.Boolean, static value => SqlJsonAccess.Scalar(value, SqlType.Boolean.Storage)),
        Cast(SqlType.Jsonb, SqlType.TinyInt, static value => SqlJsonAccess.Scalar(value, SqlType.TinyInt.Storage)),
        Cast(SqlType.Jsonb, SqlType.SmallInt, static value => SqlJsonAccess.Scalar(value, SqlType.SmallInt.Storage)),
        Cast(SqlType.Jsonb, SqlType.Integer, static value => SqlJsonAccess.Scalar(value, SqlType.Integer.Storage)),
        Cast(SqlType.Jsonb, SqlType.BigInt, static value => SqlJsonAccess.Scalar(value, SqlType.BigInt.Storage)),
        Cast(SqlType.Jsonb, SqlType.Numeric, static value => SqlJsonAccess.Scalar(value, SqlType.Numeric.Storage)),
        Cast(SqlType.Jsonb, SqlType.Real, static value => SqlJsonAccess.Scalar(value, SqlType.Real.Storage)),
        Cast(SqlType.Jsonb, SqlType.Double, static value => SqlJsonAccess.Scalar(value, SqlType.Double.Storage)),

        Cast(SqlType.Json, SqlType.Text, static value => (string)value),
        Cast(SqlType.Json, SqlType.Character, static value => (string)value),
        Cast(SqlType.Jsonb, SqlType.Text, static value => SqlCastText.JsonText((byte[])value)),
        Cast(SqlType.Jsonb, SqlType.Character, static value => SqlCastText.JsonText((byte[])value)),
        Cast(SqlType.Json, SqlType.Jsonb, SqlCastText.ParseJsonb),
        Cast(SqlType.Jsonb, SqlType.Json, static value => SqlCastText.JsonText((byte[])value)),

        // To CHAR: PostgreSQL's I/O conversions to a string type are assignment casts.
        Cast<bool, string>(SqlType.Boolean, SqlType.Character, static value => value ? "TRUE" : "FALSE"),
        Cast<sbyte, string>(SqlType.TinyInt, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture)),
        Cast<short, string>(SqlType.SmallInt, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture)),
        Cast<int, string>(SqlType.Integer, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture)),
        Cast<long, string>(SqlType.BigInt, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture)),
        Cast<decimal, string>(SqlType.Numeric, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture)),

        // From CHAR: explicit only.
        Cast<string, bool>(SqlType.Character, SqlType.Boolean, static text => bool.TryParse(text.Trim(), out bool parsed)
            ? parsed
            : throw new InvalidCastException(ErrorMessages.SqlStandardCastsCreateInvalidCast)),
        Cast<string, sbyte>(SqlType.Character, SqlType.TinyInt, static text => checked((sbyte)Whole(SqlCastConverter.ParseExactDecimal(text)))),
        Cast<string, short>(SqlType.Character, SqlType.SmallInt, static text => checked((short)Whole(SqlCastConverter.ParseExactDecimal(text)))),
        Cast<string, int>(SqlType.Character, SqlType.Integer, static text => checked((int)Whole(SqlCastConverter.ParseExactDecimal(text)))),
        Cast<string, long>(SqlType.Character, SqlType.BigInt, static text => checked((long)Whole(SqlCastConverter.ParseExactDecimal(text)))),
        Cast<string, decimal>(SqlType.Character, SqlType.Numeric, static text => SqlCastConverter.ParseExactDecimal(text)),
        Cast<string, float>(SqlType.Character, SqlType.Real, static text => ParseReal(text)),
        Cast<string, double>(SqlType.Character, SqlType.Double, static text => ParseFloat(text)),
        Cast<string, DateOnly>(SqlType.Character, SqlType.Date, static text => SqlTemporalText.ParseDate(text.Trim())),
        Cast<string, TimeOnly>(SqlType.Character, SqlType.Time, static text => SqlTemporalText.ParseTime(text)),
        Cast<string, DateTime>(SqlType.Character, SqlType.Timestamp, static text => SqlTemporalText.ParseTimestamp(text.Trim())),
        Cast<string, DateTimeOffset>(SqlType.Character, SqlType.TimestampTz, static text => SqlTemporalText.ParseTimestampWithTimeZone(text.Trim())),
        Cast<string, TimeSpan>(SqlType.Character, SqlType.Interval, static text => SqlTemporalText.ParseInterval(text)),
        Cast<string, Guid>(SqlType.Character, SqlType.Uuid, static text => Guid.Parse(text.Trim())),

        // Among the exact numbers: widenings implicit, narrowings assignment and range-checked.
        Cast<sbyte, short>(SqlType.TinyInt, SqlType.SmallInt, static value => value),
        Cast<sbyte, int>(SqlType.TinyInt, SqlType.Integer, static value => value),
        Cast<sbyte, long>(SqlType.TinyInt, SqlType.BigInt, static value => value),
        Cast<sbyte, decimal>(SqlType.TinyInt, SqlType.Numeric, static value => value),
        Cast<short, sbyte>(SqlType.SmallInt, SqlType.TinyInt, static value => checked((sbyte)value)),
        Cast<short, int>(SqlType.SmallInt, SqlType.Integer, static value => value),
        Cast<short, long>(SqlType.SmallInt, SqlType.BigInt, static value => value),
        Cast<short, decimal>(SqlType.SmallInt, SqlType.Numeric, static value => value),
        Cast<int, sbyte>(SqlType.Integer, SqlType.TinyInt, static value => checked((sbyte)value)),
        Cast<int, short>(SqlType.Integer, SqlType.SmallInt, static value => checked((short)value)),
        Cast<int, long>(SqlType.Integer, SqlType.BigInt, static value => value),
        Cast<int, decimal>(SqlType.Integer, SqlType.Numeric, static value => value),
        Cast<long, sbyte>(SqlType.BigInt, SqlType.TinyInt, static value => checked((sbyte)value)),
        Cast<long, short>(SqlType.BigInt, SqlType.SmallInt, static value => checked((short)value)),
        Cast<long, int>(SqlType.BigInt, SqlType.Integer, static value => checked((int)value)),
        Cast<long, decimal>(SqlType.BigInt, SqlType.Numeric, static value => value),
        Cast<decimal, sbyte>(SqlType.Numeric, SqlType.TinyInt, static value => checked((sbyte)Whole(value))),
        Cast<decimal, short>(SqlType.Numeric, SqlType.SmallInt, static value => checked((short)Whole(value))),
        Cast<decimal, int>(SqlType.Numeric, SqlType.Integer, static value => checked((int)Whole(value))),
        Cast<decimal, long>(SqlType.Numeric, SqlType.BigInt, static value => checked((long)Whole(value))),

        // To the binary floating-point types: from an exact number implicit; DOUBLE to REAL assignment.
        Cast<sbyte, float>(SqlType.TinyInt, SqlType.Real, static value => value),
        Cast<short, float>(SqlType.SmallInt, SqlType.Real, static value => value),
        Cast<int, float>(SqlType.Integer, SqlType.Real, static value => value),
        Cast<long, float>(SqlType.BigInt, SqlType.Real, static value => value),
        // PostgreSQL numeric.c:4691-4696 goes directly from numeric_out to float4in.
        Cast<decimal, float>(SqlType.Numeric, SqlType.Real,
            static value => float.Parse(value.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)),
        Cast<double, float>(SqlType.Double, SqlType.Real, static value => ToReal(value)),
        Cast<sbyte, double>(SqlType.TinyInt, SqlType.Double, static value => value),
        Cast<short, double>(SqlType.SmallInt, SqlType.Double, static value => value),
        Cast<int, double>(SqlType.Integer, SqlType.Double, static value => value),
        Cast<long, double>(SqlType.BigInt, SqlType.Double, static value => value),
        Cast<decimal, double>(SqlType.Numeric, SqlType.Double, static value => (double)value),
        Cast<float, double>(SqlType.Real, SqlType.Double, static value => value),

        Cast<float, sbyte>(SqlType.Real, SqlType.TinyInt, static value => checked((sbyte)WholeFloat(value))),
        Cast<float, short>(SqlType.Real, SqlType.SmallInt, static value => checked((short)WholeFloat(value))),
        Cast<float, int>(SqlType.Real, SqlType.Integer, static value => checked((int)WholeFloat(value))),
        Cast<float, long>(SqlType.Real, SqlType.BigInt, static value => checked((long)WholeFloat(value))),
        Cast<float, decimal>(SqlType.Real, SqlType.Numeric, static value => SqlCastConverter.ParseExactDecimal(value.ToString("R", CultureInfo.InvariantCulture), allowLiteralSyntax: true)),

        Cast<double, sbyte>(SqlType.Double, SqlType.TinyInt, static value => checked((sbyte)WholeFloat(value))),
        Cast<double, short>(SqlType.Double, SqlType.SmallInt, static value => checked((short)WholeFloat(value))),
        Cast<double, int>(SqlType.Double, SqlType.Integer, static value => checked((int)WholeFloat(value))),
        Cast<double, long>(SqlType.Double, SqlType.BigInt, static value => checked((long)WholeFloat(value))),
        Cast<double, decimal>(SqlType.Double, SqlType.Numeric, static value => SqlCastConverter.ParseExactDecimal(value.ToString("R", CultureInfo.InvariantCulture), allowLiteralSyntax: true)),

        // Datetime contexts: PostgreSQL pg_cast.dat:400-423; JSON/JSONB:558-561.
        // Zone-dependent values follow DIALECT.md's timestamp normalization rule.
        Cast<DateTime, DateOnly>(SqlType.Timestamp, SqlType.Date, static value => DateOnly.FromDateTime(value)),
        Cast<DateOnly, DateTime>(SqlType.Date, SqlType.Timestamp, static value => value.ToDateTime(TimeOnly.MinValue)),
        Cast<DateOnly, DateTimeOffset>(SqlType.Date, SqlType.TimestampTz, static value => new DateTimeOffset(value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)),
        Cast<DateTime, TimeOnly>(SqlType.Timestamp, SqlType.Time, static value => TimeOnly.FromDateTime(value)),
        Cast<DateTime, DateTimeOffset>(SqlType.Timestamp, SqlType.TimestampTz, static value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeSpan.Zero)),
        Cast<DateTimeOffset, DateTime>(SqlType.TimestampTz, SqlType.Timestamp, static value => DateTime.SpecifyKind(value.UtcDateTime, DateTimeKind.Unspecified)),
        Cast<DateTimeOffset, DateOnly>(SqlType.TimestampTz, SqlType.Date, static value => DateOnly.FromDateTime(value.UtcDateTime)),
        Cast<DateTimeOffset, TimeOnly>(SqlType.TimestampTz, SqlType.Time, static value => TimeOnly.FromDateTime(value.UtcDateTime)),
        Cast<TimeOnly, TimeSpan>(SqlType.Time, SqlType.Interval, static value => value.ToTimeSpan()),
        Cast<TimeSpan, TimeOnly>(SqlType.Interval, SqlType.Time, static value => value.Ticks >= 0 && value.Ticks < TimeSpan.TicksPerDay
            ? new TimeOnly(value.Ticks) : throw new InvalidCastException(ErrorMessages.CastIntervalTimeRange)),
    ];

    // PostgreSQL numeric.c rounds ties away from zero and float.c uses rint.
    // Array elements and relational function outputs round before range checks.
    private static object RoundForInteger(object value) => value switch
    {
        decimal number => decimal.Round(number, MidpointRounding.AwayFromZero),
        float number => MathF.Round(number),
        double number => Math.Round(number),
        _ => value,
    };

    /// <summary>Refuses a fractional value for an integer target: truncation is not supported.</summary>
    private static decimal Whole(decimal value)
        => decimal.Truncate(value) == value
            ? value
            : throw new InvalidCastException(ErrorMessages.SqlStandardCastsWholeInvalidCast);

    /// <summary>Reads text as a binary floating-point number: no grouping, as for the exact numbers.</summary>
    internal static double ParseFloat(string text)
    {
        string input = text.Trim();
        double value = double.Parse(input, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (double.IsInfinity(value) && !input.Equals("Infinity", StringComparison.OrdinalIgnoreCase)
            && !input.Equals("+Infinity", StringComparison.OrdinalIgnoreCase) && !input.Equals("-Infinity", StringComparison.OrdinalIgnoreCase))
        {
            throw new OverflowException(ErrorMessages.CastDoubleOverflow);
        }
        if (value == 0)
        {
            int exponent = input.IndexOfAny(['e', 'E']);
            ReadOnlySpan<char> mantissa = exponent < 0 ? input.AsSpan() : input.AsSpan(0, exponent);
            if (mantissa.ContainsAnyInRange('1', '9')) { throw new OverflowException(ErrorMessages.CastDoubleUnderflow); }
        }
        return value;
    }

    private static double WholeFloat(double value)
    {
        // PostgreSQL float.c:1267-1270 classifies NaN and infinities as range errors.
        if (!double.IsFinite(value)) { throw new OverflowException(ErrorMessages.CastIntegerRange); }
        return Math.Truncate(value) == value ? value : throw new InvalidCastException(ErrorMessages.CastIntegerWhole);
    }

    /// <summary>Narrows to REAL, refusing a finite value REAL overflows or underflows to zero, as PostgreSQL does.</summary>
    // A first rounding to DOUBLE can land on a REAL midpoint; parse directly for the target.
    internal static float ParseReal(string text)
        => CheckReal(ParseFloat(text), float.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture));

    private static float ToReal(double value) => CheckReal(value, (float)value);

    private static float CheckReal(double value, float narrowed)
    {
        if (float.IsInfinity(narrowed) && !double.IsInfinity(value))
        {
            throw new OverflowException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlStandardCastsCheckRealOverflow, value.ToString(CultureInfo.InvariantCulture)));
        }
        if (narrowed == 0f && value != 0d)
        {
            throw new OverflowException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlStandardCastsCheckRealOverflow2, value.ToString(CultureInfo.InvariantCulture)));
        }

        return narrowed;
    }
}
