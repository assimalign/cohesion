using System;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Creates samples with usual values, with the smallest and the largest ones, and with a space.
/// </summary>
internal static class SampleData
{
    private static readonly DateTime _moment = new(2026, 12, 24, 13, 37, 59, 123);

    public static SampleEntity Create(int id) => new()
    {
        Id = id,
        Boolean = true,
        SByte = -5,
        Byte = 200,
        Int16 = -300,
        UInt16 = 40_000,
        Int32 = -70_000,
        UInt32 = 3_000_000_000,
        Int64 = -5_000_000_000,
        UInt64 = 10_000_000_000_000_000_000,
        Single = 0.1f,
        Double = 0.1,
        Decimal = 12.5m,
        Char = 'x',
        Text = "O'Reilly \"@p0\" \n\u00e9 \ud83d\ude00",
        Document = """{"a":[1,2.50,null],"b":"c"}""",
        Bytes = [1, 0, 255],
        Guid = new Guid("0b2f6c3e-0a4d-4a57-8d5e-1f2a3b4c5d6e"),
        Date = new DateOnly(2026, 12, 24),
        Time = new TimeOnly(13, 37, 59, 123),
        Duration = new TimeSpan(-1, 2, 3, 4, 5),
        Moment = _moment,
        Instant = new DateTimeOffset(_moment, TimeSpan.Zero),
        Number = CustomerLevel.Silver,
        Name = CustomerLevel.Silver,
        Label = CustomerLevel.Silver,
        Flags = Permissions.Read | Permissions.Delete,
        Maybe = 0,
        MaybeBytes = [7],
        MaybeName = CustomerLevel.Basic
    };

    // The largest floating-point numbers are left out, because a document cannot have them.
    public static SampleEntity CreateSmallest(int id) => new()
    {
        Id = id,
        SByte = sbyte.MinValue,
        Int16 = short.MinValue,
        Int32 = int.MinValue,
        Int64 = long.MinValue,
        Single = -1e28f,
        Double = -1e28,
        Decimal = -999_999_999_999_999_999.9999999999m,
        Char = '0',
        Moment = DateTime.MinValue,
        Duration = TimeSpan.MinValue
    };

    public static SampleEntity CreateLargest(int id) => new()
    {
        Id = id,
        SByte = sbyte.MaxValue,
        Byte = byte.MaxValue,
        Int16 = short.MaxValue,
        UInt16 = ushort.MaxValue,
        Int32 = int.MaxValue,
        UInt32 = uint.MaxValue,
        Int64 = long.MaxValue,
        UInt64 = ulong.MaxValue,
        Single = 1.2345679e10f,
        Double = 1.2345678901234567e20,
        Decimal = 999_999_999_999_999_999.9999999999m,
        Char = '\u20ac',
        Text = new string('\u20ac', 1_000),
        Document = "null",
        Bytes = new byte[1_000],
        Guid = Guid.AllBitsSet,
        Date = DateOnly.MaxValue,
        Time = TimeOnly.MaxValue,
        Duration = TimeSpan.MaxValue,
        Moment = DateTime.MaxValue,
        Instant = DateTimeOffset.MaxValue,
        Number = CustomerLevel.Gold,
        Name = CustomerLevel.Gold,
        Label = CustomerLevel.Gold,
        Flags = (Permissions)255
    };

    // A database can drop a space at the end of a text, and with it a whole character.
    public static SampleEntity CreateSpace(int id) => new()
    {
        Id = id,
        Char = ' ',
        Text = "a b",
        UInt64 = 5
    };

    public static void Copy<TEntity>(TEntity source, TEntity target) where TEntity : class, IOrmEntity<TEntity>
    {
        object?[] values = new object?[TEntity.Members.Count];
        TEntity.GetValues(source, values);
        for (int i = 0; i < values.Length; i++)
        {
            TEntity.SetValue(target, i, values[i]);
        }
    }
}
