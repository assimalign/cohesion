using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class PluralNameTests
{
    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - PluralName: Should form the regular English plural")]
    [InlineData("User", "Users")]
    [InlineData("Key", "Keys")]
    [InlineData("Category", "Categories")]
    [InlineData("Address", "Addresses")]
    [InlineData("Box", "Boxes")]
    [InlineData("Waltz", "Waltzes")]
    [InlineData("Branch", "Branches")]
    [InlineData("Wish", "Wishes")]
    [InlineData("Settings", "Settings")]
    [InlineData("Person", "Persons")]
    public void Get_WithName_ShouldReturnPlural(string name, string plural)
        => PluralName.Get(name).ShouldBe(plural);
}
