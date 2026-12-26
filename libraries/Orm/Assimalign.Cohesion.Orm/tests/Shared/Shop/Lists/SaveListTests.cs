using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Stores lists and reads them. The class with the tests of a database derives from it.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveListTests<TData> : SaveTestBase<TData> where TData : PersonData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - List: Should store items of every type and read the same ones")]
    public async Task SaveChangesAsync_ItemsOfEveryType_ReadsTheSameItems()
    {
        SampleEntity[] samples = [CreateSample(1), new() { Id = 2 }, new() { Id = 3, Numbers = [.. Enumerable.Range(0, 500)] }];
        await using (IOrmContext context = Data.CreateSamples())
        {
            samples.ToList().ForEach(context.Samples.Add);
            (await context.SaveChangesAsync()).ShouldBe(3);
        }

        (await Data.ReadSamplesAsync()).ShouldBeEquivalentTo(samples);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - List: Should see a change inside a list and an array")]
    public async Task SaveChangesAsync_ChangedItem_StoresTheList()
    {
        await using IOrmContext context = Data.CreateSamples();
        SampleEntity sample = CreateSample(1);
        context.Samples.Add(sample);
        await context.SaveChangesAsync();
        (await context.SaveChangesAsync()).ShouldBe(0);

        sample.Numbers.Add(4);
        sample.Texts[0] = "changed";
        sample.Parts[0][0] = 9;
        sample.Letters.Remove('a');
        (await context.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadSamplesAsync()).ShouldBeEquivalentTo(new[] { sample });
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - List: Should see a change inside a list that was read")]
    public async Task SaveChangesAsync_ChangedItemOfAReadEntity_StoresTheList()
    {
        await using (IOrmContext context = Data.CreateSamples())
        {
            context.Samples.Add(CreateSample(1));
            await context.SaveChangesAsync();
        }

        await using IOrmContext other = Data.CreateSamples();
        SampleEntity sample = (await other.Samples.FindAsync([1]))!;
        sample.Texts[0] = "new";
        sample.Numbers.Add(4);

        (await other.SaveChangesAsync()).ShouldBe(1);

        SampleEntity stored = (await Data.ReadSamplesAsync()).ShouldHaveSingleItem();
        stored.Texts.ShouldBe(["new", null, ""]);
        stored.Numbers.ShouldBe([3, -1, 3, 4]);
    }

    private static SampleEntity CreateSample(int id) => new()
    {
        Id = id,
        Numbers = [3, -1, 3],
        Texts = ["a", null, ""],
        Customers = [new CustomerId(2), new CustomerId(1)],
        Letters = ['a', 'b'],
        Levels = [CustomerLevel.Gold, CustomerLevel.Basic],
        Parts = [[1], [], [2, 3]],
        Counts = [1, null, ulong.MaxValue],
        MaybeDates = [new DateOnly(2000, 2, 29)]
    };
}
