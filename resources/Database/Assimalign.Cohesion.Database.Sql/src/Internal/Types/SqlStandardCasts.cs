using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;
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
    private const SqlCastContext explicitContext = SqlCastContext.Explicit;
    private const SqlCastContext assignmentContext = SqlCastContext.Assignment;
    private const SqlCastContext implicitContext = SqlCastContext.Implicit;

    private static readonly SqlCast[] _casts = Create();
    private static readonly SqlCast[] _elementCasts = CreateElementCasts();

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
    internal static bool Contains(SqlCast cast) => Array.IndexOf(_casts, cast) >= 0 || Array.IndexOf(_elementCasts, cast) >= 0;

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
            SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer, static value => value ? 1 : 0, explicitContext),
            SqlCast.Create<int, bool>(SqlType.Integer, SqlType.Boolean, static value => value != 0, explicitContext),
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

    private static SqlCast[] Create() =>
    [
        new SqlCast(SqlType.Text, SqlType.Geometry, explicitContext, static value => SqlSpatial.Input(value, DatabaseType.Geometry)),
        new SqlCast(SqlType.Text, SqlType.Geography, explicitContext, static value => SqlSpatial.Input(value, DatabaseType.Geography)),
        new SqlCast(SqlType.Binary, SqlType.Geometry, explicitContext, static value => SqlSpatial.Input(value, DatabaseType.Geometry)),
        new SqlCast(SqlType.Binary, SqlType.Geography, explicitContext, static value => SqlSpatial.Input(value, DatabaseType.Geography)),
        new SqlCast(SqlType.Geometry, SqlType.Geography, implicitContext, static value => SqlSpatial.Input(value, DatabaseType.Geography)),
        new SqlCast(SqlType.Geography, SqlType.Geometry, explicitContext, static value => ((DatabaseGeography)value).Geometry),
        new SqlCast(SqlType.Geometry, SqlType.Binary, explicitContext, static value => ((DatabaseGeometry)value).ToWkb(true)),
        new SqlCast(SqlType.Geography, SqlType.Binary, explicitContext, static value => ((DatabaseGeography)value).ToWkb(true)),
        new SqlCast(SqlType.Geometry, SqlType.Text, assignmentContext, static value => ((DatabaseGeometry)value).ToWkt(true)),
        new SqlCast(SqlType.Geography, SqlType.Text, assignmentContext, static value => ((DatabaseGeography)value).ToWkt(true)),

        // PostgreSQL pg_cast.dat:318-325: bpchar -> text strips, text -> bpchar pads
        // only when the target modifier is applied (varchar shares the text identity here).
        SqlCast.Create<string, string>(SqlType.Character, SqlType.Text, static value => value.TrimEnd(' '), implicitContext),
        SqlCast.Create<string, string>(SqlType.Text, SqlType.Character, static value => value, implicitContext),

        // To text: PostgreSQL's I/O conversions to a string type are assignment casts.
        SqlCast.Create<bool, string>(SqlType.Boolean, SqlType.Text, static value => value ? "TRUE" : "FALSE", assignmentContext),
        SqlCast.Create<sbyte, string>(SqlType.TinyInt, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),
        SqlCast.Create<short, string>(SqlType.SmallInt, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),
        SqlCast.Create<int, string>(SqlType.Integer, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),
        SqlCast.Create<long, string>(SqlType.BigInt, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),
        SqlCast.Create<decimal, string>(SqlType.Numeric, SqlType.Text, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),

        SqlCast.Create<float, string>(SqlType.Real, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<float, string>(SqlType.Real, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<double, string>(SqlType.Double, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<double, string>(SqlType.Double, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<DateOnly, string>(SqlType.Date, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<DateOnly, string>(SqlType.Date, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<TimeOnly, string>(SqlType.Time, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<TimeOnly, string>(SqlType.Time, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<DateTime, string>(SqlType.Timestamp, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<DateTime, string>(SqlType.Timestamp, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<DateTimeOffset, string>(SqlType.TimestampTz, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<DateTimeOffset, string>(SqlType.TimestampTz, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<TimeSpan, string>(SqlType.Interval, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<TimeSpan, string>(SqlType.Interval, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<Guid, string>(SqlType.Uuid, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<Guid, string>(SqlType.Uuid, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<byte[], string>(SqlType.Binary, SqlType.Text, static value => SqlCastText.Format(value), assignmentContext),
        SqlCast.Create<byte[], string>(SqlType.Binary, SqlType.Character, static value => SqlCastText.Format(value), assignmentContext),

        // From text: explicit only.
        SqlCast.Create<string, bool>(SqlType.Text, SqlType.Boolean, static text => bool.TryParse(text.Trim(), out bool parsed)
            ? parsed
            : throw new InvalidCastException(ErrorMessages.SqlStandardCastsCreateInvalidCast), explicitContext),
        SqlCast.Create<string, sbyte>(SqlType.Text, SqlType.TinyInt, static text => checked((sbyte)Whole(SqlCastConverter.ParseExactDecimal(text))), explicitContext),
        SqlCast.Create<string, short>(SqlType.Text, SqlType.SmallInt, static text => checked((short)Whole(SqlCastConverter.ParseExactDecimal(text))), explicitContext),
        SqlCast.Create<string, int>(SqlType.Text, SqlType.Integer, static text => checked((int)Whole(SqlCastConverter.ParseExactDecimal(text))), explicitContext),
        SqlCast.Create<string, long>(SqlType.Text, SqlType.BigInt, static text => checked((long)Whole(SqlCastConverter.ParseExactDecimal(text))), explicitContext),
        SqlCast.Create<string, decimal>(SqlType.Text, SqlType.Numeric, static text => SqlCastConverter.ParseExactDecimal(text), explicitContext),
        SqlCast.Create<string, float>(SqlType.Text, SqlType.Real, static text => ParseReal(text), explicitContext),
        SqlCast.Create<string, double>(SqlType.Text, SqlType.Double, static text => ParseFloat(text), explicitContext),
        SqlCast.Create<string, DateOnly>(SqlType.Text, SqlType.Date, static text => SqlTemporalText.ParseDate(text.Trim()), explicitContext),
        SqlCast.Create<string, TimeOnly>(SqlType.Text, SqlType.Time, static text => SqlTemporalText.ParseTime(text), explicitContext),
        SqlCast.Create<string, DateTime>(SqlType.Text, SqlType.Timestamp, static text => SqlTemporalText.ParseTimestamp(text.Trim()), explicitContext),
        SqlCast.Create<string, DateTimeOffset>(SqlType.Text, SqlType.TimestampTz, static text => SqlTemporalText.ParseTimestampWithTimeZone(text.Trim()), explicitContext),
        SqlCast.Create<string, TimeSpan>(SqlType.Text, SqlType.Interval, static text => SqlTemporalText.ParseInterval(text), explicitContext),
        SqlCast.Create<string, Guid>(SqlType.Text, SqlType.Uuid, static text => Guid.Parse(text.Trim()), explicitContext),

        SqlCast.Create<string, byte[]>(SqlType.Text, SqlType.Binary, static text => SqlCastText.ParseBinary(text), explicitContext),
        new(SqlType.Text, SqlType.Json, explicitContext, static value => SqlCastText.ValidateJson(SqlCastText.CharacterInput(value))),
        new(SqlType.Text, SqlType.Jsonb, explicitContext, SqlCastText.ParseJsonb),
        SqlCast.Create<string, byte[]>(SqlType.Character, SqlType.Binary, static text => SqlCastText.ParseBinary(text), explicitContext),
        new(SqlType.Character, SqlType.Json, explicitContext, static value => SqlCastText.ValidateJson(SqlCastText.CharacterInput(value))),
        new(SqlType.Character, SqlType.Jsonb, explicitContext, SqlCastText.ParseJsonb),
        new(SqlType.Json, SqlType.Boolean, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Boolean.Storage)),
        new(SqlType.Json, SqlType.TinyInt, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.TinyInt.Storage)),
        new(SqlType.Json, SqlType.SmallInt, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.SmallInt.Storage)),
        new(SqlType.Json, SqlType.Integer, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Integer.Storage)),
        new(SqlType.Json, SqlType.BigInt, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.BigInt.Storage)),
        new(SqlType.Json, SqlType.Numeric, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Numeric.Storage)),
        new(SqlType.Json, SqlType.Real, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Real.Storage)),
        new(SqlType.Json, SqlType.Double, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Double.Storage)),
        new(SqlType.Jsonb, SqlType.Boolean, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Boolean.Storage)),
        new(SqlType.Jsonb, SqlType.TinyInt, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.TinyInt.Storage)),
        new(SqlType.Jsonb, SqlType.SmallInt, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.SmallInt.Storage)),
        new(SqlType.Jsonb, SqlType.Integer, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Integer.Storage)),
        new(SqlType.Jsonb, SqlType.BigInt, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.BigInt.Storage)),
        new(SqlType.Jsonb, SqlType.Numeric, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Numeric.Storage)),
        new(SqlType.Jsonb, SqlType.Real, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Real.Storage)),
        new(SqlType.Jsonb, SqlType.Double, explicitContext, static value => SqlJsonAccess.Scalar(value, SqlType.Double.Storage)),

        new(SqlType.Json, SqlType.Text, assignmentContext, static value => (string)value),
        new(SqlType.Json, SqlType.Character, assignmentContext, static value => (string)value),
        new(SqlType.Jsonb, SqlType.Text, assignmentContext, static value => SqlCastText.JsonText((byte[])value)),
        new(SqlType.Jsonb, SqlType.Character, assignmentContext, static value => SqlCastText.JsonText((byte[])value)),
        new(SqlType.Json, SqlType.Jsonb, assignmentContext, SqlCastText.ParseJsonb),
        new(SqlType.Jsonb, SqlType.Json, assignmentContext, static value => SqlCastText.JsonText((byte[])value)),

        // To CHAR: PostgreSQL's I/O conversions to a string type are assignment casts.
        SqlCast.Create<bool, string>(SqlType.Boolean, SqlType.Character, static value => value ? "TRUE" : "FALSE", assignmentContext),
        SqlCast.Create<sbyte, string>(SqlType.TinyInt, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),
        SqlCast.Create<short, string>(SqlType.SmallInt, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),
        SqlCast.Create<int, string>(SqlType.Integer, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),
        SqlCast.Create<long, string>(SqlType.BigInt, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),
        SqlCast.Create<decimal, string>(SqlType.Numeric, SqlType.Character, static value => value.ToString(CultureInfo.InvariantCulture), assignmentContext),

        // From CHAR: explicit only.
        SqlCast.Create<string, bool>(SqlType.Character, SqlType.Boolean, static text => bool.TryParse(text.Trim(), out bool parsed)
            ? parsed
            : throw new InvalidCastException(ErrorMessages.SqlStandardCastsCreateInvalidCast), explicitContext),
        SqlCast.Create<string, sbyte>(SqlType.Character, SqlType.TinyInt, static text => checked((sbyte)Whole(SqlCastConverter.ParseExactDecimal(text))), explicitContext),
        SqlCast.Create<string, short>(SqlType.Character, SqlType.SmallInt, static text => checked((short)Whole(SqlCastConverter.ParseExactDecimal(text))), explicitContext),
        SqlCast.Create<string, int>(SqlType.Character, SqlType.Integer, static text => checked((int)Whole(SqlCastConverter.ParseExactDecimal(text))), explicitContext),
        SqlCast.Create<string, long>(SqlType.Character, SqlType.BigInt, static text => checked((long)Whole(SqlCastConverter.ParseExactDecimal(text))), explicitContext),
        SqlCast.Create<string, decimal>(SqlType.Character, SqlType.Numeric, static text => SqlCastConverter.ParseExactDecimal(text), explicitContext),
        SqlCast.Create<string, float>(SqlType.Character, SqlType.Real, static text => ParseReal(text), explicitContext),
        SqlCast.Create<string, double>(SqlType.Character, SqlType.Double, static text => ParseFloat(text), explicitContext),
        SqlCast.Create<string, DateOnly>(SqlType.Character, SqlType.Date, static text => SqlTemporalText.ParseDate(text.Trim()), explicitContext),
        SqlCast.Create<string, TimeOnly>(SqlType.Character, SqlType.Time, static text => SqlTemporalText.ParseTime(text), explicitContext),
        SqlCast.Create<string, DateTime>(SqlType.Character, SqlType.Timestamp, static text => SqlTemporalText.ParseTimestamp(text.Trim()), explicitContext),
        SqlCast.Create<string, DateTimeOffset>(SqlType.Character, SqlType.TimestampTz, static text => SqlTemporalText.ParseTimestampWithTimeZone(text.Trim()), explicitContext),
        SqlCast.Create<string, TimeSpan>(SqlType.Character, SqlType.Interval, static text => SqlTemporalText.ParseInterval(text), explicitContext),
        SqlCast.Create<string, Guid>(SqlType.Character, SqlType.Uuid, static text => Guid.Parse(text.Trim()), explicitContext),

        // Among the exact numbers: widenings implicit, narrowings assignment and range-checked.
        SqlCast.Create<sbyte, short>(SqlType.TinyInt, SqlType.SmallInt, static value => value, implicitContext),
        SqlCast.Create<sbyte, int>(SqlType.TinyInt, SqlType.Integer, static value => value, implicitContext),
        SqlCast.Create<sbyte, long>(SqlType.TinyInt, SqlType.BigInt, static value => value, implicitContext),
        SqlCast.Create<sbyte, decimal>(SqlType.TinyInt, SqlType.Numeric, static value => value, implicitContext),
        SqlCast.Create<short, sbyte>(SqlType.SmallInt, SqlType.TinyInt, static value => checked((sbyte)value), assignmentContext),
        SqlCast.Create<short, int>(SqlType.SmallInt, SqlType.Integer, static value => value, implicitContext),
        SqlCast.Create<short, long>(SqlType.SmallInt, SqlType.BigInt, static value => value, implicitContext),
        SqlCast.Create<short, decimal>(SqlType.SmallInt, SqlType.Numeric, static value => value, implicitContext),
        SqlCast.Create<int, sbyte>(SqlType.Integer, SqlType.TinyInt, static value => checked((sbyte)value), assignmentContext),
        SqlCast.Create<int, short>(SqlType.Integer, SqlType.SmallInt, static value => checked((short)value), assignmentContext),
        SqlCast.Create<int, long>(SqlType.Integer, SqlType.BigInt, static value => value, implicitContext),
        SqlCast.Create<int, decimal>(SqlType.Integer, SqlType.Numeric, static value => value, implicitContext),
        SqlCast.Create<long, sbyte>(SqlType.BigInt, SqlType.TinyInt, static value => checked((sbyte)value), assignmentContext),
        SqlCast.Create<long, short>(SqlType.BigInt, SqlType.SmallInt, static value => checked((short)value), assignmentContext),
        SqlCast.Create<long, int>(SqlType.BigInt, SqlType.Integer, static value => checked((int)value), assignmentContext),
        SqlCast.Create<long, decimal>(SqlType.BigInt, SqlType.Numeric, static value => value, implicitContext),
        SqlCast.Create<decimal, sbyte>(SqlType.Numeric, SqlType.TinyInt, static value => checked((sbyte)Whole(value)), assignmentContext),
        SqlCast.Create<decimal, short>(SqlType.Numeric, SqlType.SmallInt, static value => checked((short)Whole(value)), assignmentContext),
        SqlCast.Create<decimal, int>(SqlType.Numeric, SqlType.Integer, static value => checked((int)Whole(value)), assignmentContext),
        SqlCast.Create<decimal, long>(SqlType.Numeric, SqlType.BigInt, static value => checked((long)Whole(value)), assignmentContext),

        // To the binary floating-point types: from an exact number implicit; DOUBLE to REAL assignment.
        SqlCast.Create<sbyte, float>(SqlType.TinyInt, SqlType.Real, static value => value, implicitContext),
        SqlCast.Create<short, float>(SqlType.SmallInt, SqlType.Real, static value => value, implicitContext),
        SqlCast.Create<int, float>(SqlType.Integer, SqlType.Real, static value => value, implicitContext),
        SqlCast.Create<long, float>(SqlType.BigInt, SqlType.Real, static value => value, implicitContext),
        // PostgreSQL numeric.c:4691-4696 goes directly from numeric_out to float4in.
        SqlCast.Create<decimal, float>(SqlType.Numeric, SqlType.Real,
            static value => float.Parse(value.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture), implicitContext),
        SqlCast.Create<double, float>(SqlType.Double, SqlType.Real, static value => ToReal(value), assignmentContext),
        SqlCast.Create<sbyte, double>(SqlType.TinyInt, SqlType.Double, static value => value, implicitContext),
        SqlCast.Create<short, double>(SqlType.SmallInt, SqlType.Double, static value => value, implicitContext),
        SqlCast.Create<int, double>(SqlType.Integer, SqlType.Double, static value => value, implicitContext),
        SqlCast.Create<long, double>(SqlType.BigInt, SqlType.Double, static value => value, implicitContext),
        SqlCast.Create<decimal, double>(SqlType.Numeric, SqlType.Double, static value => (double)value, implicitContext),
        SqlCast.Create<float, double>(SqlType.Real, SqlType.Double, static value => value, implicitContext),

        SqlCast.Create<float, sbyte>(SqlType.Real, SqlType.TinyInt, static value => checked((sbyte)WholeFloat(value)), assignmentContext),
        SqlCast.Create<float, short>(SqlType.Real, SqlType.SmallInt, static value => checked((short)WholeFloat(value)), assignmentContext),
        SqlCast.Create<float, int>(SqlType.Real, SqlType.Integer, static value => checked((int)WholeFloat(value)), assignmentContext),
        SqlCast.Create<float, long>(SqlType.Real, SqlType.BigInt, static value => checked((long)WholeFloat(value)), assignmentContext),
        SqlCast.Create<float, decimal>(SqlType.Real, SqlType.Numeric, static value => SqlCastConverter.ParseExactDecimal(value.ToString("R", CultureInfo.InvariantCulture), allowLiteralSyntax: true), assignmentContext),

        SqlCast.Create<double, sbyte>(SqlType.Double, SqlType.TinyInt, static value => checked((sbyte)WholeFloat(value)), assignmentContext),
        SqlCast.Create<double, short>(SqlType.Double, SqlType.SmallInt, static value => checked((short)WholeFloat(value)), assignmentContext),
        SqlCast.Create<double, int>(SqlType.Double, SqlType.Integer, static value => checked((int)WholeFloat(value)), assignmentContext),
        SqlCast.Create<double, long>(SqlType.Double, SqlType.BigInt, static value => checked((long)WholeFloat(value)), assignmentContext),
        SqlCast.Create<double, decimal>(SqlType.Double, SqlType.Numeric, static value => SqlCastConverter.ParseExactDecimal(value.ToString("R", CultureInfo.InvariantCulture), allowLiteralSyntax: true), assignmentContext),

        // Datetime contexts: PostgreSQL pg_cast.dat:400-423; JSON/JSONB:558-561.
        // Zone-dependent values follow DIALECT.md's timestamp normalization rule.
        SqlCast.Create<DateTime, DateOnly>(SqlType.Timestamp, SqlType.Date, static value => DateOnly.FromDateTime(value), assignmentContext),
        SqlCast.Create<DateOnly, DateTime>(SqlType.Date, SqlType.Timestamp, static value => value.ToDateTime(TimeOnly.MinValue), implicitContext),
        SqlCast.Create<DateOnly, DateTimeOffset>(SqlType.Date, SqlType.TimestampTz, static value => new DateTimeOffset(value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), implicitContext),
        SqlCast.Create<DateTime, TimeOnly>(SqlType.Timestamp, SqlType.Time, static value => TimeOnly.FromDateTime(value), assignmentContext),
        SqlCast.Create<DateTime, DateTimeOffset>(SqlType.Timestamp, SqlType.TimestampTz, static value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeSpan.Zero), implicitContext),
        SqlCast.Create<DateTimeOffset, DateTime>(SqlType.TimestampTz, SqlType.Timestamp, static value => DateTime.SpecifyKind(value.UtcDateTime, DateTimeKind.Unspecified), assignmentContext),
        SqlCast.Create<DateTimeOffset, DateOnly>(SqlType.TimestampTz, SqlType.Date, static value => DateOnly.FromDateTime(value.UtcDateTime), assignmentContext),
        SqlCast.Create<DateTimeOffset, TimeOnly>(SqlType.TimestampTz, SqlType.Time, static value => TimeOnly.FromDateTime(value.UtcDateTime), assignmentContext),
        SqlCast.Create<TimeOnly, TimeSpan>(SqlType.Time, SqlType.Interval, static value => value.ToTimeSpan(), implicitContext),
        SqlCast.Create<TimeSpan, TimeOnly>(SqlType.Interval, SqlType.Time, static value => value.Ticks >= 0 && value.Ticks < TimeSpan.TicksPerDay
            ? new TimeOnly(value.Ticks) : throw new InvalidCastException(ErrorMessages.CastIntervalTimeRange), assignmentContext),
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
