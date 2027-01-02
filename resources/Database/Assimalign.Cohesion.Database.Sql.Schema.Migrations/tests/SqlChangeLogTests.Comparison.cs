using System;
using System.Collections.Generic;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Compare: Should keep literal case and the spacing the engine returned")]
    [InlineData("x = 'Ab''C' AND y = 'A'", "X = 'Ab''C' and Y = 'A'", true)]
    [InlineData("x = 'Ab''C' AND y = 'A'", "X = 'Ab''c' and Y = 'A'", false)]
    [InlineData("\"O'Neil\" = 'A'", "\"o'neil\" = 'A'", true)]
    [InlineData("\"O'Neil\" = 'A'", "\"O'Neil\" = 'a'", false)]
    [InlineData("a + b", "a+b", false)]
    [InlineData("a + b", "a+  b", false)]
    public void SameValue_CatalogExpression_ShouldKeepLiteralContents(string left, string right, bool equal)
        => SqlCatalogComparison.SameValue(left, right).ShouldBe(equal);

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Compare: Should respect cancellation while considering missing objects")]
    public void Compare_CancelledDuringComparison_ShouldStopBeforeReadingTheNextObject()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var other = new SqlMigrationCatalog();
        other.Objects.Add("one", new("one", "schema"));
        other.Objects.Add("two", new("two", "schema"));
        var scope = new HashSet<string>(new CancelOnComparison(cancellation)) { "one", "two" };

        // Act
        var error = Should.Throw<OperationCanceledException>(() =>
            SqlCatalogComparison.Compare(new SqlMigrationCatalog(), other, scope, cancellation.Token));

        // Assert
        error.CancellationToken.ShouldBe(cancellation.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Compare: Should count only names seen during adoption and compare both ways")]
    public void Compare_AdoptionScope_ShouldKeepDroppedObjectsAndIgnoreUnrelatedOnes()
    {
        // Arrange
        var log = new SqlMigrationCatalog();
        log.Objects.Add("created", new("table dbo.created", "table"));
        log.Objects["created"].Add("column A", "INTEGER");
        var existing = new SqlMigrationCatalog();
        existing.Objects.Add("removed", new("table dbo.removed", "table"));
        existing.Objects["removed"].Add("column B", "INTEGER");
        existing.Objects["removed"].Add("constraint PK", "PRIMARY KEY (B)");
        existing.Objects.Add("unrelated", new("table dbo.unrelated", "table"));
        var scope = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CREATED", "REMOVED" };

        // Act
        var result = SqlCatalogComparison.Compare(log, existing, scope);

        // Assert
        result.Distance.ShouldBe(5);
        result.Differences.ShouldBe(2);
        result.Message.ShouldBe("table dbo.created: only the change log produces it.\n" +
            "table dbo.removed: only the database has it.");
    }
}
