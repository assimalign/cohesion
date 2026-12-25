using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public sealed class SqlValueTests : SaveValueTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should store the largest and the smallest floating-point numbers")]
    public async Task SaveChangesAsync_ExtremeNumbers_ReadsTheSameNumbers()
    {
        (float, double)[] numbers = [(float.MinValue, double.MinValue), (float.MaxValue, double.MaxValue), (float.Epsilon, double.Epsilon), (-0f, -0.0)];
        await using SampleContext context = Data.CreateSamples();
        foreach (var (index, (single, number)) in numbers.Index())
        {
            SampleEntity sample = CreateSample(index);
            (sample.Single, sample.Double) = (single, number);
            context.Samples.Add(sample);
        }

        await context.SaveChangesAsync();

        (await ReadAsync()).Select(s => (s.Single, s.Double)).ShouldBe(numbers);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should print a whole number without a fraction")]
    public async Task Where_NumberAsText_FindsWhatCSharpFinds()
    {
        (ulong, long)[] numbers = [(7, -7), (ulong.MaxValue, long.MinValue)];
        await using SampleContext context = Data.CreateSamples();
        foreach (var (index, (large, small)) in numbers.Index())
        {
            SampleEntity sample = CreateSample(index);
            (sample.UInt64, sample.Int64) = (large, small);
            context.Samples.Add(sample);
        }

        await context.SaveChangesAsync();

        foreach (var (index, (large, small)) in numbers.Index())
        {
            string first = large.ToString(CultureInfo.InvariantCulture);
            string second = small.ToString(CultureInfo.InvariantCulture);
            (await context.Samples.Where(s => s.UInt64.ToString() == first && s.Int64.ToString() == second).Select(s => s.Id).ToListAsync()).ShouldBe([index]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should refuse to find a value in an array that has it in another form")]
    public async Task Where_ItemInAnotherForm_Refuses()
    {
        await using SampleContext context = Data.CreateSamples();
        SampleEntity sample = CreateSample(1);
        context.Samples.Add(sample);
        await context.SaveChangesAsync();

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await context.Samples.Where(s => s.Levels.Contains(s.Number)).ToListAsync());

        error.Message.ShouldStartWith("SQL cannot evaluate");
        sample.Levels[0] = CustomerLevel.Silver;
        await context.SaveChangesAsync();
        (await context.Samples.Where(s => s.Levels.Contains(s.Name)).ToListAsync()).ShouldBe([sample], "both have the name");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should name the property that cannot hold what is stored, but not the value")]
    public async Task ToListAsync_ValueOfAnotherType_NamesTheProperty()
    {
        await using SampleContext context = Data.CreateSamples();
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
            await Data.Database.ExecuteAsync("ALTER TABLE \"Sample\" ALTER COLUMN \"Text\" DROP NOT NULL");
            await Data.Database.ExecuteAsync($"UPDATE \"Sample\" SET {values}");
            return (await Should.ThrowAsync<InvalidOperationException>(ReadAsync)).Message;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should refuse a property whose type SQL does not have")]
    public async Task Model_WithUnknownType_Throws()
    {
        await using BookmarkContext context = new(Data.Database.Client);

        Should.Throw<InvalidOperationException>(() => context.Model).Message.ShouldBe(
            "BookmarkEntity.Address is stored as Uri, and SQL has no type for it. Store it as a text, a number, a date, a GUID or binary data.");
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

[OrmEntity]
internal sealed partial class BookmarkEntity
{
    public int Id { get; set; }

    public Uri? Address { get; set; }
}
