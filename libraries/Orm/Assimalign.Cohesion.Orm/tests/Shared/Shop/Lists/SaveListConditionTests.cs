using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Finds entities also by the items of their stored lists. The class with the tests of a database that can store lists derives from it.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveListConditionTests<TData> : SaveConditionTests<TData> where TData : SaveData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - List: Should find an item of a stored list as C# does, also null")]
    public async Task Where_ItemOfList_FindsWhatCSharpFinds()
    {
        SampleEntity[] samples = [SampleData.Create(1), SampleData.CreateSmallest(2), SampleData.CreateLargest(3), SampleData.CreateSpace(4)];
        (samples[0].Numbers, samples[0].Texts, samples[0].Letters) = ([3, -1, 3], ["a", null, ""], ['a', 'b']);
        (samples[0].Levels, samples[0].Counts) = ([CustomerLevel.Gold, CustomerLevel.Basic], [1, null, ulong.MaxValue]);
        samples[2].Numbers = [.. Enumerable.Range(0, 500)];
        (samples[3].Letters, samples[3].Levels, samples[3].Counts) = ([' ', 'c'], [CustomerLevel.Basic], [5, null]);
        string? none = null;

        await CompareAsync(samples, s => s.Numbers.Contains(3), s => !s.Numbers.Contains(3), s => s.Texts.Contains("a"), s => !s.Texts.Contains("a"), s => s.Texts.Contains(none),
            s => s.Counts.Contains(1), s => !s.Counts.Contains(100), s => s.Counts.Contains(null), s => s.Counts.Contains(s.UInt64), s => s.Counts.Contains(s.Maybe == null ? (ulong?)null : s.UInt64),
            s => s.Letters.Contains('b'), s => s.Letters.Contains(' '), s => s.Letters.Contains(s.Char), s => s.Levels.Contains(s.Name), s => s.Levels.Contains(s.Label));

        await using IOrmContext context = Data.CreateSamples();
        (await context.Query<SampleEntity>().OrderBy(s => s.Id).Select(s => s.Counts.Contains(100)).ToListAsync()).ShouldBe([false, false, false, false]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - List: Should refuse to find a character in a stored list of numbers")]
    public async Task Where_CharacterInNumbers_Refuses()
    {
        await using IOrmContext context = Data.CreateSamples();

        await Should.ThrowAsync<NotSupportedException>(async () => await context.Query<SampleEntity>().Where(s => s.Numbers.Contains(s.Char)).ToListAsync());
    }
}
