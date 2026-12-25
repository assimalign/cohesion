using System.Linq;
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
    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should store every type and read the same value")]
    public async Task SaveChangesAsync_EveryType_ReadsTheSameValues()
    {
        SampleEntity[] samples = [SampleData.Create(1), SampleData.CreateSmallest(2), SampleData.CreateLargest(3)];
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
        SampleEntity sample = SampleData.Create(1);
        context.Samples.Add(sample);
        await context.SaveChangesAsync();

        foreach (SampleEntity values in new[] { SampleData.CreateLargest(1), SampleData.CreateSmallest(1), SampleData.Create(1) })
        {
            SampleData.Copy(values, sample);
            (await context.SaveChangesAsync()).ShouldBe(1);
            (await ReadAsync()).ShouldBeEquivalentTo(new[] { values });
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should see no change in what was only read")]
    public async Task SaveChangesAsync_LoadedValues_SendsNothing()
    {
        await using IOrmContext context = Data.CreateSamples();
        new[] { SampleData.Create(1), SampleData.CreateSmallest(2), SampleData.CreateLargest(3) }.ToList().ForEach(context.Samples.Add);
        await context.SaveChangesAsync();
        await using IOrmContext other = Data.CreateSamples();
        (await other.Samples.ToListAsync()).Count.ShouldBe(3);
        Data.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(0);
        (await other.SaveChangesAsync()).ShouldBe(0);

        Data.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should see a change inside binary data")]
    public async Task SaveChangesAsync_ChangedByte_StoresTheData()
    {
        await using IOrmContext context = Data.CreateSamples();
        SampleEntity sample = SampleData.Create(1);
        context.Samples.Add(sample);
        await context.SaveChangesAsync();

        sample.Bytes[0] = 9;
        (await context.SaveChangesAsync()).ShouldBe(1);

        (await ReadAsync()).ShouldBeEquivalentTo(new[] { sample });
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    private protected Task<SampleEntity[]> ReadAsync() => SaveData.ReadAsync(Data.CreateSamples(), context => context.Samples.OrderBy(s => s.Id), sample => sample);
}
