using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Finds entities by what was saved. The class with the tests of a database derives from it when that can be queried.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveConditionTests<TData> : SaveTestBase<TData> where TData : SaveData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should find an entity by a value of every type")]
    public async Task Where_ValueOfEveryType_FindsTheEntity()
    {
        await using IOrmContext context = Data.CreateSamples();
        SampleEntity sample = SampleData.Create(1);
        context.Samples.Add(sample);
        context.Samples.Add(SampleData.CreateLargest(2));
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
            (await context.Query<SampleEntity>().Where(condition).Select(s => s.Id).ToListAsync()).ShouldBe([1], condition.ToString());
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should compare and convert values of every type as C# does")]
    public async Task Where_ValuesOfEveryType_FindsWhatCSharpFinds()
    {
        SampleEntity[] samples = [SampleData.Create(1), SampleData.CreateSmallest(2), SampleData.CreateLargest(3), SampleData.CreateSpace(4)];
        DateTimeOffset instant = new(samples[0].Moment, TimeSpan.FromHours(1));
        char[] letters = [' ', 'x'];
        byte[] bytes = [1, 0, 255];
        byte[] seven = [7];

        await CompareAsync(samples, s => s.SByte < 0, s => s.Byte >= 200, s => s.Int16 > s.SByte, s => s.UInt16 > 1, s => s.Int32 < -1, s => s.UInt32 > int.MaxValue,
            s => s.Int64 < s.Int32, s => s.UInt64 > long.MaxValue, s => s.Single > 0.05f, s => s.Double <= 0.1, s => s.Decimal > 12.4m, s => s.Guid > Guid.Empty,
            s => s.Date > new DateOnly(2001, 1, 1), s => s.Time < new TimeOnly(13, 0), s => s.Duration < TimeSpan.Zero, s => s.Moment.Year == 2026,
            s => s.Instant > instant, s => s.Number > CustomerLevel.Basic, s => s.Name == s.Label, s => s.Name != s.MaybeName, s => s.Flags > Permissions.Write,
            s => s.Maybe > -1, s => s.Maybe == null, s => s.Byte * 2 > s.SByte, s => (long)s.UInt32 > s.Int64,
            s => s.Char == ' ', s => s.Char > '\t', s => s.Char < 'x', s => letters.Contains(s.Char), s => s.Text.Contains(s.Char), s => s.Text.StartsWith(s.Char),
            s => s.Text.Replace(s.Char, '-') == "a-b", s => s.Char + "!" == " !", s => s.Char.ToString() == " ",
            s => s.Bytes.SequenceEqual(bytes), s => !s.Bytes.SequenceEqual(bytes), s => seven.SequenceEqual(s.MaybeBytes!), s => !s.MaybeBytes!.SequenceEqual(seven));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Values: Should refuse to compare a character with a stored number")]
    public async Task Where_CharacterAndNumber_Refuses()
    {
        await using IOrmContext context = Data.CreateSamples();
        Expression<Func<SampleEntity, bool>>[] conditions = [s => s.Char >= s.Int32, s => s.UInt16 == s.Char];

        foreach (Expression<Func<SampleEntity, bool>> condition in conditions)
        {
            await Should.ThrowAsync<NotSupportedException>(async () => await context.Query<SampleEntity>().Where(condition).ToListAsync(), condition.ToString());
        }
    }

    // Saves the samples, and compares what the database finds with what C# finds. A condition that finds nothing says too little.
    private protected async Task CompareAsync(SampleEntity[] samples, params Expression<Func<SampleEntity, bool>>[] conditions)
    {
        await using IOrmContext context = Data.CreateSamples();
        samples.ToList().ForEach(context.Samples.Add);
        await context.SaveChangesAsync();
        List<string> differences = [];
        foreach (Expression<Func<SampleEntity, bool>> condition in conditions)
        {
            string expected = string.Join(", ", samples.Where(condition.Compile()).Select(s => s.Id));
            string found;
            try
            {
                found = string.Join(", ", await context.Query<SampleEntity>().Where(condition).OrderBy(s => s.Id).Select(s => s.Id).ToListAsync());
            }
            catch (Exception error)
            {
                found = error.Message;
            }

            if (found != expected || expected.Length == 0)
            {
                differences.Add($"{condition} finds {found}, and C# finds {expected}: {Data.Statements.LastOrDefault()}");
            }
        }

        differences.ShouldBeEmpty();
    }
}
