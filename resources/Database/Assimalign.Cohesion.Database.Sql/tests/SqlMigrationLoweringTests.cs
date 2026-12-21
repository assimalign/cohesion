using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlMigrationLoweringTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Domain names exclude reserved words and pseudo-types")]
    [InlineData("some", "reserved by the SQL dialect")]
    [InlineData("LOCALTIME", "reserved by the SQL dialect")]
    [InlineData("LOCALTIMESTAMP", "reserved by the SQL dialect")]
    [InlineData("ANY", "a pseudo-type's name")]
    [InlineData("anyelement", "a pseudo-type's name")]
    [InlineData("ANYNUMERIC", "a pseudo-type's name")]
    public void CreateDomain_ReservedName_ShouldExplainRefusal(string name, string reason)
    {
        // Act
        var failure = Should.Throw<ArgumentException>(() => SqlType.CreateDomain(name, SqlType.Integer));

        // Assert
        failure.ParamName.ShouldBe("name");
        failure.Message.ShouldContain($"'{name}' is {reason} and cannot name a domain.", Case.Sensitive);
    }
}
