using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A path datetime with PostgreSQL's calendar, microsecond precision and explicit offset.</summary>
internal readonly record struct SqlJsonPathDateTime
{
    private const int cycleDays = 146097;
    private const int firstDay = -1721426; // Julian day zero relative to 0001-01-01.
    private const long second = 1_000_000;
    private const long day = 86400 * second;
    private static readonly int _dateEnd = ToDay(5874898, 1, 1);
    private static readonly int _timestampEnd = ToDay(294277, 1, 1);
    private static readonly int _timestampEpoch = new DateOnly(2000, 1, 1).DayNumber;

    private Kind Type { get; init; }
    private int Day { get; init; }
    private long Time { get; init; }
    private int Offset { get; init; }
    private bool IsClock => Type is Kind.Time or Kind.TimeTz;
    private bool HasOffset => Type is Kind.TimeTz or Kind.TimestampTz;

    private SqlJsonPathDateTime(Kind type, int date, long time, int offset = 0)
    { Type = type; Day = date; Time = time; Offset = offset; }

    internal string TypeName => Type switch
    {
        Kind.Date => "date",
        Kind.Time => "time without time zone",
        Kind.TimeTz => "time with time zone",
        Kind.Timestamp => "timestamp without time zone",
        _ => "timestamp with time zone",
    };

    internal static SqlJsonPathDateTime FromItem(object value) => value switch
    {
        SqlJsonPathDateTime parsed => parsed,
        DateOnly date => new(Kind.Date, date.DayNumber, 0),
        TimeOnly time => new(Kind.Time, 0, time.Ticks / 10),
        DateTime stamp => new(Kind.Timestamp, DateOnly.FromDateTime(stamp).DayNumber, stamp.TimeOfDay.Ticks / 10),
        DateTimeOffset stamp => new(Kind.TimestampTz, DateOnly.FromDateTime(stamp.UtcDateTime).DayNumber, stamp.UtcDateTime.TimeOfDay.Ticks / 10),
        _ => throw Invalid(),
    };

    internal static SqlJsonPathDateTime Parse(string text)
    {
        var input = text.AsSpan().TrimEnd(" \t\r\n\v\f");
        var dateInput = input;
        if (ReadInteger(ref dateInput, out int year, out _) && Take(ref dateInput, '-') &&
            ReadInteger(ref dateInput, out int month, out _) && Take(ref dateInput, '-') &&
            ReadInteger(ref dateInput, out int date, out _))
        {
            // The YYYY field maps a signed BC year to the astronomical year.
            if (year < 0) { year++; }
            month = month == 0 ? 1 : month;
            date = date == 0 ? 1 : date;
            if (year is < -4713 or > 5874897 || month is < 1 or > 12 || date < 1 ||
                date > DateTime.DaysInMonth(CycleYear(year, out _), month)) { throw Invalid(); }
            int days = ToDay(year, month, date);
            if (dateInput.IsEmpty)
            {
                if (days < firstDay || days >= _dateEnd) { throw Invalid(); }
                return new(Kind.Date, days, 0);
            }
            if ((Take(ref dateInput, 'T') || Take(ref dateInput, ' ')) &&
                ReadClock(dateInput, out long time, out int? offset))
            {
                var stamp = new SqlJsonPathDateTime(offset.HasValue ? Kind.TimestampTz : Kind.Timestamp, days, time, offset ?? 0);
                stamp.CheckTimestamp();
                return stamp;
            }
            throw Invalid();
        }
        if (ReadClock(input, out long clock, out int? zone))
        { return new(zone.HasValue ? Kind.TimeTz : Kind.Time, 0, clock, zone ?? 0); }
        throw Invalid();
    }

    private static bool ReadClock(ReadOnlySpan<char> input, out long time, out int? offset)
    {
        time = 0;
        offset = null;
        if (!ReadInteger(ref input, out int hour, out _) || hour is < 0 or > 23 || !Take(ref input, ':') ||
            !ReadInteger(ref input, out int minute, out _) || minute is < 0 or > 59 || !Take(ref input, ':') ||
            !ReadInteger(ref input, out int seconds, out _) || seconds is < 0 or > 59) { return false; }

        int micros = 0;
        if (Take(ref input, '.'))
        {
            if (!ReadInteger(ref input, out micros, out int width) || micros is < 0 or >= (int)second) { return false; }
            for (; width < 6; width++) { micros *= 10; }
        }
        time = (hour * 3600L + minute * 60 + seconds) * second + micros;
        if (input.IsEmpty) { return true; }

        // PostgreSQL 17's TZ format adds abbreviations. The ISO UTC
        // designator and its UTC aliases have a fixed meaning here.
        if (input.Equals("Z", StringComparison.OrdinalIgnoreCase) || input.Equals("UTC", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("UT", StringComparison.OrdinalIgnoreCase) || input.Equals("GMT", StringComparison.OrdinalIgnoreCase))
        {
            offset = 0;
            return true;
        }
        bool negative = Take(ref input, '-');
        if (!negative && !Take(ref input, '+')) { Take(ref input, ' '); }
        if (!ReadInteger(ref input, out int offsetHour, out _) || offsetHour is < 0 or > 15) { return false; }
        int offsetMinute = 0;
        if (Take(ref input, ':') && (!ReadInteger(ref input, out offsetMinute, out _) || offsetMinute is < 0 or > 59))
        { return false; }
        if (!input.IsEmpty) { return false; }
        offset = (offsetHour * 3600 + offsetMinute * 60) * (negative ? -1 : 1);
        return true;
    }

    private static bool Take(ref ReadOnlySpan<char> source, char character)
    {
        if (source.IsEmpty || source[0] != character) { return false; }
        source = source[1..];
        return true;
    }

    private static bool ReadInteger(ref ReadOnlySpan<char> source, out int number, out int width)
    {
        var input = source.TrimStart(" \t\r\n\v\f");
        int start = !input.IsEmpty && input[0] is '+' or '-' ? 1 : 0;
        int end = start;
        while (end < input.Length && char.IsAsciiDigit(input[end])) { end++; }
        width = source.Length - input.Length + end;
        source = input[end..];
        number = 0;
        return end > start && int.TryParse(input[..end], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
    }

    internal SqlJsonPathDateTime Convert(SqlJsonPath.Method method, long? precision)
    {
        if (precision > int.MaxValue) { throw Invalid(); }
        var result = method switch
        {
            SqlJsonPath.Method.DateTime => this,
            SqlJsonPath.Method.Date => Type switch
            {
                Kind.Date or Kind.Timestamp => new(Kind.Date, Day, 0),
                Kind.TimestampTz => throw ZoneRequired(),
                _ => throw Invalid(),
            },
            SqlJsonPath.Method.Time => Type switch
            {
                Kind.Time or Kind.Timestamp => new(Kind.Time, 0, Time),
                Kind.TimeTz or Kind.TimestampTz => throw ZoneRequired(),
                _ => throw Invalid(),
            },
            SqlJsonPath.Method.TimeTz => Type switch
            {
                Kind.TimeTz => this,
                Kind.Time or Kind.TimestampTz => throw ZoneRequired(),
                _ => throw Invalid(),
            },
            SqlJsonPath.Method.Timestamp => Type switch
            {
                Kind.Date or Kind.Timestamp => new(Kind.Timestamp, Day, Time),
                Kind.TimestampTz => throw ZoneRequired(),
                _ => throw Invalid(),
            },
            _ => Type switch
            {
                Kind.TimestampTz => this,
                Kind.Date or Kind.Timestamp => throw ZoneRequired(),
                _ => throw Invalid(),
            },
        };
        if (precision is < 6) { result = result.Round((int)precision.Value); }
        if (result.Type is Kind.Timestamp or Kind.TimestampTz) { result.CheckTimestamp(); }
        return result;
    }

    private SqlJsonPathDateTime Round(int precision)
    {
        long factor = second;
        for (int index = 0; index < precision; index++) { factor /= 10; }
        var (utcDay, utcTime) = ToUtc();
        // Timestamp typmods round half away from PostgreSQL's timestamp epoch.
        long half = !IsClock && utcDay < _timestampEpoch ? factor / 2 - 1 : factor / 2;
        long rounded = (utcTime + half) / factor * factor;
        if (IsClock) { return this with { Time = rounded }; }
        var (localDay, localTime) = Normalize(utcDay, rounded + Offset * second);
        return this with { Day = localDay, Time = localTime };
    }

    internal int? Compare(SqlJsonPathDateTime other)
    {
        if (IsClock != other.IsClock) { return null; }
        if (HasOffset != other.HasOffset) { throw ZoneRequired(); }
        if (IsClock)
        {
            int order = (Time - Offset * second).CompareTo(other.Time - other.Offset * second);
            return order != 0 ? order : other.Offset.CompareTo(Offset);
        }
        return ToUtc().CompareTo(other.ToUtc());
    }

    private (int Day, long Time) ToUtc() => IsClock ? (Day, Time) : Normalize(Day, Time - Offset * second);

    private static (int Day, long Time) Normalize(int date, long time)
    {
        if (time < 0) { return (date - 1, time + day); }
        if (time >= day) { return (date + 1, time - day); }
        return (date, time);
    }

    private void CheckTimestamp()
    {
        var (date, _) = ToUtc();
        if (date < firstDay || date >= _timestampEnd) { throw Invalid(); }
    }

    internal string FormatJson()
    {
        // The UTC instant of a zoned timestamp may be representable even
        // when its local spelling falls before Julian day zero.
        if (!IsClock && Day < firstDay)
        { throw new SqlExecutionException("CS02094", ErrorMessages.JsonPathDateTimeOutput); }
        return Format('T', longOffset: true);
    }

    internal string FormatForValue(DatabaseType target)
    {
        if (Type != Kind.TimestampTz) { return Format(' ', longOffset: false); }
        var (utcDay, utcTime) = ToUtc();
        return new SqlJsonPathDateTime(Kind.TimestampTz, utcDay, utcTime).Format(' ', longOffset: target == DatabaseType.DateTimeOffset);
    }

    private string Format(char separator, bool longOffset)
    {
        string zone = string.Empty;
        if (HasOffset)
        {
            int minutes = Math.Abs(Offset / 60);
            char sign = Offset < 0 ? '-' : '+';
            zone = longOffset || minutes % 60 != 0
                ? FormattableString.Invariant($"{sign}{minutes / 60:D2}:{minutes % 60:D2}")
                : FormattableString.Invariant($"{sign}{minutes / 60:D2}");
        }
        string clock = Type == Kind.Date ? string.Empty : FormatClock(Time) + zone;
        if (IsClock) { return clock; }

        int cycles = FloorDivide(Day, cycleDays);
        var date = DateOnly.FromDayNumber(Day - cycles * cycleDays);
        int year = date.Year + cycles * 400;
        string calendar = FormattableString.Invariant($"{(year > 0 ? year : 1 - year):D4}-{date.Month:D2}-{date.Day:D2}");
        string era = year <= 0 ? " BC" : string.Empty;
        return Type == Kind.Date ? calendar + era : calendar + separator + clock + era;
    }

    private static string FormatClock(long time)
    {
        long whole = time / second;
        string clock = FormattableString.Invariant($"{whole / 3600:D2}:{whole / 60 % 60:D2}:{whole % 60:D2}");
        long fraction = time % second;
        return fraction == 0 ? clock : clock + "." + fraction.ToString("D6", CultureInfo.InvariantCulture).TrimEnd('0');
    }

    private static int ToDay(int year, int month, int date)
    {
        int withinCycle = CycleYear(year, out int cycles);
        return cycles * cycleDays + new DateOnly(withinCycle, month, date).DayNumber;
    }

    private static int CycleYear(int year, out int cycles)
    {
        cycles = FloorDivide(year - 1, 400);
        return year - cycles * 400;
    }

    private static int FloorDivide(int value, int divisor) => value / divisor - (value % divisor < 0 ? 1 : 0);

    internal static SqlExecutionException Invalid() => new("CS02094", ErrorMessages.JsonPathDateTimeInput);
    private static SqlExecutionException ZoneRequired() => new("CS02095", ErrorMessages.JsonPathDateTimeZone);

    private enum Kind { Date, Time, TimeTz, Timestamp, TimestampTz }
}
