using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Stores values of every type and reads them. The class with the tests of a database derives from it.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveValueTests<TData> : SaveTestBase<TData> where TData : SaveData, new()
{
    private static readonly DateTime _moment = new(2026, 12, 24, 13, 37, 59, 123);

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should store every type and read the same value")]
    public async Task SaveChangesAsync_EveryType_ReadsTheSameValues()
    {
        SampleEntity[] samples = [CreateSample(1), CreateSmallest(2), CreateLargest(3)];
        await using (IOrmContext context = Data.CreateSamples())
        {
            samples.ToList().ForEach(context.Samples.Add);
            (await context.SaveChangesAsync()).ShouldBe(3);
        }

        (await ReadAsync()).ShouldBeEquivalentTo(samples);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should change every type")]
    public async Task SaveChangesAsync_ChangedValues_StoresThem()
    {
        await using IOrmContext context = Data.CreateSamples();
        SampleEntity sample = CreateSample(1);
        context.Samples.Add(sample);
        await context.SaveChangesAsync();

        foreach (SampleEntity values in new[] { CreateLargest(1), CreateSmallest(1), CreateSample(1) })
        {
            Copy(values, sample);
            (await context.SaveChangesAsync()).ShouldBe(1);
            (await ReadAsync()).ShouldBeEquivalentTo(new[] { values });
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should see no change in what was only read")]
    public async Task SaveChangesAsync_LoadedValues_SendsNothing()
    {
        await using IOrmContext context = Data.CreateSamples();
        new[] { CreateSample(1), CreateSmallest(2), CreateLargest(3) }.ToList().ForEach(context.Samples.Add);
        await context.SaveChangesAsync();
        await using IOrmContext other = Data.CreateSamples();
        (await other.Samples.ToListAsync()).Count.ShouldBe(3);
        Data.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(0);
        (await other.SaveChangesAsync()).ShouldBe(0);

        Data.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should find an entity by a value of every type")]
    public async Task Where_ValueOfEveryType_FindsTheEntity()
    {
        await using IOrmContext context = Data.CreateSamples();
        SampleEntity sample = CreateSample(1);
        context.Samples.Add(sample);
        context.Samples.Add(CreateLargest(2));
        await context.SaveChangesAsync();
        Expression<Func<SampleEntity, bool>>[] conditions =
        [
            s => s.Boolean == sample.Boolean, s => s.SByte == sample.SByte, s => s.Byte == sample.Byte, s => s.Int16 == sample.Int16,
            s => s.UInt16 == sample.UInt16, s => s.Int32 == sample.Int32, s => s.UInt32 == sample.UInt32, s => s.Int64 == sample.Int64,
            s => s.UInt64 == sample.UInt64, s => s.Single == sample.Single, s => s.Double == sample.Double, s => s.Decimal == sample.Decimal,
            s => s.Char == sample.Char, s => s.Text == sample.Text, s => s.Bytes == sample.Bytes, s => s.Guid == sample.Guid,
            s => s.Date == sample.Date, s => s.Time == sample.Time, s => s.Duration == sample.Duration, s => s.Moment == sample.Moment,
            s => s.Instant == sample.Instant, s => s.Number == sample.Number, s => s.Name == sample.Name, s => s.Label == sample.Label,
            s => s.Flags == sample.Flags, s => s.Maybe == sample.Maybe, s => s.MaybeBytes == sample.MaybeBytes, s => s.MaybeName == sample.MaybeName,
            s => s.UInt64 / 3 == sample.UInt64 / 3
        ];

        foreach (Expression<Func<SampleEntity, bool>> condition in conditions)
        {
            (await context.Samples.Where(condition).Select(s => s.Id).ToListAsync()).ShouldBe([1], condition.ToString());
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should see a change inside an array and a list")]
    public async Task SaveChangesAsync_ChangedItem_StoresTheArray()
    {
        await using IOrmContext context = Data.CreateSamples();
        SampleEntity sample = CreateSample(1);
        context.Samples.Add(sample);
        await context.SaveChangesAsync();

        sample.Bytes[0] = 9;
        sample.Numbers.Add(4);
        sample.Texts[0] = "changed";
        sample.Parts[0][0] = 9;
        sample.Letters.Remove('a');
        (await context.SaveChangesAsync()).ShouldBe(1);

        (await ReadAsync()).ShouldBeEquivalentTo(new[] { sample });
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    private protected static SampleEntity CreateSample(int id) => new()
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
        Numbers = [3, -1, 3],
        Texts = ["a", null, ""],
        Customers = [new CustomerId(2), new CustomerId(1)],
        Letters = ['a', 'b'],
        Levels = [CustomerLevel.Gold, CustomerLevel.Basic],
        Parts = [[1], [], [2, 3]],
        Counts = [1, null, ulong.MaxValue],
        Maybe = 0,
        MaybeBytes = [7],
        MaybeName = CustomerLevel.Basic,
        MaybeDates = [new DateOnly(2000, 2, 29)]
    };

    // The largest floating-point numbers are left out, because a document cannot have them.
    private static SampleEntity CreateSmallest(int id) => new()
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

    private static SampleEntity CreateLargest(int id) => new()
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
        Flags = (Permissions)255,
        Numbers = [.. Enumerable.Range(0, 500)]
    };

    private static void Copy<TEntity>(TEntity source, TEntity target) where TEntity : class, IOrmEntity<TEntity>
    {
        object?[] values = new object?[TEntity.Members.Count];
        TEntity.GetValues(source, values);
        for (int i = 0; i < values.Length; i++)
        {
            TEntity.SetValue(target, i, values[i]);
        }
    }

    private protected Task<SampleEntity[]> ReadAsync() => SaveData.ReadAsync(Data.CreateSamples(), context => context.Samples.OrderBy(s => s.Id), sample => sample);
}
