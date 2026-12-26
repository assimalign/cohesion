using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public sealed class KeyValueValueTests : SaveValueTests<PersonFixture>
{
    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Values: Should refuse a number that JSON does not have")]
    [InlineData(double.NaN, 0f, "SampleEntity.Double has a value that cannot be stored. JSON has no number for NaN.")]
    [InlineData(double.NegativeInfinity, 0f, "SampleEntity.Double has a value that cannot be stored. JSON has no number for -Infinity.")]
    [InlineData(0d, float.PositiveInfinity, "SampleEntity.Single has a value that cannot be stored. JSON has no number for Infinity.")]
    public async Task SaveChangesAsync_NumberOutsideOfJson_NamesTheProperty(double large, float small, string message)
    {
        await using SampleContext context = new(Data.Database.Client);
        SampleEntity sample = SampleData.Create(1);
        (sample.Double, sample.Single) = (large, small);
        context.Set<SampleEntity>().Add(sample);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await context.SaveChangesAsync())).Message.ShouldBe(message);

        (sample.Double, sample.Single) = (double.MaxValue, float.MinValue);
        (await context.SaveChangesAsync()).ShouldBe(1);
        (await Data.ReadSamplesAsync()).ShouldHaveSingleItem().ShouldBeEquivalentTo(sample);
    }
}
