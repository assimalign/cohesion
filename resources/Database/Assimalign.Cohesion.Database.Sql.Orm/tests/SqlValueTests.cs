using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlValueTests : IAsyncLifetime
{
    private static readonly DateTime _moment = new(2026, 12, 24, 13, 37, 59, 123);

    private SqlTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await SqlTestDatabase.CreateAsync(SampleContext.Script);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should store every type and read the same value")]
    public async Task SaveChangesAsync_EveryType_ReadsTheSameValues()
    {
        SampleEntity[] samples = [CreateSample(1), CreateSmallest(2), CreateLargest(3)];
        await using (SampleContext context = new(_database.Client))
        {
            samples.ToList().ForEach(context.Samples.Add);
            (await context.SaveChangesAsync()).ShouldBe(3);
        }

        (await ReadAsync()).ShouldBeEquivalentTo(samples);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should change every type")]
    public async Task SaveChangesAsync_ChangedValues_StoresThem()
    {
        await using SampleContext context = new(_database.Client);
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

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should see no change in what was only read")]
    public async Task SaveChangesAsync_LoadedValues_SendsNothing()
    {
        await using SampleContext context = new(_database.Client);
        new[] { CreateSample(1), CreateSmallest(2), CreateLargest(3) }.ToList().ForEach(context.Samples.Add);
        await context.SaveChangesAsync();
        await using SampleContext other = new(_database.Client);
        (await other.Samples.ToListAsync()).Count.ShouldBe(3);
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(0);
        (await other.SaveChangesAsync()).ShouldBe(0);

        _database.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should find a row by a value of every type")]
    public async Task Where_ValueOfEveryType_FindsTheRow()
    {
        await using SampleContext context = new(_database.Client);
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
            s => s.Flags == sample.Flags, s => s.Maybe == sample.Maybe, s => s.MaybeBytes == sample.MaybeBytes, s => s.MaybeName == sample.MaybeName
        ];

        foreach (Expression<Func<SampleEntity, bool>> condition in conditions)
        {
            (await context.Samples.Where(condition).Select(s => s.Id).ToListAsync()).ShouldBe([1], condition.ToString());
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should refuse to find a value in an array that has it in another form")]
    public async Task Where_ItemInAnotherForm_Refuses()
    {
        await using SampleContext context = new(_database.Client);
        SampleEntity sample = CreateSample(1);
        context.Samples.Add(sample);
        await context.SaveChangesAsync();

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await context.Samples.Where(s => s.Levels.Contains(s.Number)).ToListAsync());

        error.Message.ShouldStartWith("SQL cannot evaluate");
        sample.Levels[0] = CustomerLevel.Silver;
        await context.SaveChangesAsync();
        (await context.Samples.Where(s => s.Levels.Contains(s.Name)).ToListAsync()).ShouldBe([sample], "both have the name");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should see a change inside an array and a list")]
    public async Task SaveChangesAsync_ChangedItem_StoresTheArray()
    {
        await using SampleContext context = new(_database.Client);
        SampleEntity sample = CreateSample(1);
        context.Samples.Add(sample);
        await context.SaveChangesAsync();
        _database.Statements.Clear();

        sample.Bytes[0] = 9;
        sample.Numbers.Add(4);
        sample.Texts[0] = "changed";
        sample.Parts[0][0] = 9;
        sample.Letters.Remove('a');
        (await context.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(
            ["""UPDATE "Sample" SET "Bytes" = @p0, "Numbers" = @p1, "Texts" = @p2, "Letters" = @p3, "Parts" = @p4 WHERE "Id" = @p5"""]);
        (await ReadAsync()).ShouldBeEquivalentTo(new[] { sample });
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should name the property that cannot hold what is stored, but not the value")]
    public async Task ToListAsync_ValueOfAnotherType_NamesTheProperty()
    {
        await using SampleContext context = new(_database.Client);
        context.Samples.Add(CreateSample(1));
        await context.SaveChangesAsync();

        (await RefuseAsync("\"Name\" = 'Platinum'")).ShouldBe(
            "SampleEntity.Name is stored as CustomerLevel, and cannot hold the String in its column. Change the type of the property, or correct the value.");
        (await RefuseAsync("\"Name\" = 'Gold', \"Byte\" = 300")).ShouldBe(
            "SampleEntity.Byte is stored as Byte, and cannot hold the Int16 in its column. Change the type of the property, or correct the value.");
        (await RefuseAsync("\"Byte\" = 1, \"Numbers\" = ARRAY[1, NULL]")).ShouldBe(
            "SampleEntity.Numbers is stored as Int32[], and cannot hold the Array in its column. Change the type of the property, or correct the value.");
        (await RefuseAsync("\"Numbers\" = ARRAY[1], \"Text\" = NULL")).ShouldBe(
            "SampleEntity.Text does not allow null, but the column Sample.Text has no value in a row. Make the property nullable.");

        async Task<string> RefuseAsync(string values)
        {
            await _database.ExecuteAsync("ALTER TABLE \"Sample\" ALTER COLUMN \"Text\" DROP NOT NULL");
            await _database.ExecuteAsync($"UPDATE \"Sample\" SET {values}");
            return (await Should.ThrowAsync<InvalidOperationException>(ReadAsync)).Message;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should refuse a property whose type SQL does not have")]
    public async Task Model_WithUnknownType_Throws()
    {
        await using BookmarkContext context = new(_database.Client);

        Should.Throw<InvalidOperationException>(() => context.Model).Message.ShouldBe(
            "BookmarkEntity.Address is stored as Uri, and SQL has no type for it. Store it as a text, a number, a date, a GUID or binary data.");
    }

    private static SampleEntity CreateSample(int id) => new()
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

    private static SampleEntity CreateSmallest(int id) => new()
    {
        Id = id,
        SByte = sbyte.MinValue,
        Int16 = short.MinValue,
        Int32 = int.MinValue,
        Int64 = long.MinValue,
        Single = float.MinValue,
        Double = double.MinValue,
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
        Single = float.MaxValue,
        Double = double.MaxValue,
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

    private async Task<SampleEntity[]> ReadAsync()
    {
        await using SampleContext context = new(_database.Client);
        return [.. await context.Samples.OrderBy(s => s.Id).ToListAsync()];
    }

    private sealed class BookmarkContext : SqlContext
    {
        public BookmarkContext(SqlClient client)
            : base(client)
        {
        }

        protected override void ConfigureModel(SqlModelBuilder model) => model.Table<BookmarkEntity>();
    }
}
