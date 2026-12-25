using System.Threading.Tasks;

using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public sealed class GraphSaveConditionTests : SaveConditionTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Values: Should write a whole number as C# does")]
    public Task Where_NumberAsText_FindsWhatCSharpFinds()
        => CompareAsync([SampleData.CreateSmallest(1), SampleData.CreateLargest(2), SampleData.CreateSpace(3)],
            s => s.Int64.ToString() == "-9223372036854775808", s => s.UInt64.ToString() == "18446744073709551615", s => s.UInt64.ToString() == "5");
}
