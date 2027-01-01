using System;
using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

/// <summary>
/// Covers the declaration side of the change log. The run side is a scaffold, and the last test pins
/// that a build says so before it changes the database.
/// </summary>
public sealed class SqlChangeLogTests : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("cohesion-changelog-").FullName;

    public void Dispose() => Directory.Delete(_path, true);

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ChangeLog: Should keep change sets in declaration order")]
    public void Build_SeveralChangeSets_ShouldKeepOrderAndDetails()
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("users")
            .Author("ada")
            .Comment("The first table.")
            .Sql("CREATE TABLE Users (Id INT PRIMARY KEY);")
            .Rollback("DROP TABLE Users;");
        builder.ChangeSet("active-users").Sql("CREATE OR REPLACE VIEW ActiveUsers AS SELECT Id FROM Users;").RunOnChange();
        builder.AllowRollback();

        // Act
        var log = builder.Build();

        // Assert
        log.AllowsRollback.ShouldBeTrue();
        log.ChangeSets.ShouldBe(
        [
            new SqlChangeSet("users", "ada", "The first table.", "CREATE TABLE Users (Id INT PRIMARY KEY);",
                "DROP TABLE Users;", RunsOnChange: false),
            new SqlChangeSet("active-users", null, null,
                "CREATE OR REPLACE VIEW ActiveUsers AS SELECT Id FROM Users;", null, RunsOnChange: true),
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ChangeSet: Should refuse an ID that differs only in case")]
    public void ChangeSet_DuplicateIdWithOtherCase_ShouldThrow()
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("users").Sql("CREATE TABLE Users (Id INT PRIMARY KEY);");

        // Act
        var error = Should.Throw<ArgumentException>(() => builder.ChangeSet("Users"));

        // Assert
        error.ParamName.ShouldBe("id");
        error.Message.ShouldContain("Users", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ChangeSet: Should refuse an invalid ID")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("two\nlines")]
    public void ChangeSet_InvalidId_ShouldThrow(string id)
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();

        // Act and assert
        Should.Throw<ArgumentException>(() => builder.ChangeSet(id)).ParamName.ShouldBe("id");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ChangeSet: Should limit the ID to 96 characters")]
    public void ChangeSet_LongId_ShouldAcceptOnlyTheLimit()
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();

        // Act and assert
        builder.ChangeSet(new string('a', SqlChangeLogBuilder.MaximumIdLength)).ShouldNotBeNull();
        Should.Throw<ArgumentException>(() => builder.ChangeSet(new string('b', SqlChangeLogBuilder.MaximumIdLength + 1)))
            .ParamName.ShouldBe("id");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ChangeLog: Should refuse a change set without SQL at once")]
    public void ChangeLog_ChangeSetWithoutSql_ShouldThrowFromTheCall()
    {
        // Arrange
        var engine = SqlDatabaseEngine.CreateBuilder("changelog");

        // Act
        var error = Should.Throw<InvalidOperationException>(() => engine.AddDatabase("app", database =>
            database.ChangeLog(log => log.ChangeSet("users").Comment("No SQL."))));

        // Assert
        error.Message.ShouldContain("users", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ChangeLog: Should append later calls to the same log")]
    public void ChangeLog_SecondCall_ShouldShareTheIds()
    {
        // Arrange
        var engine = SqlDatabaseEngine.CreateBuilder("changelog");

        // Act and assert
        engine.AddDatabase("app", database =>
        {
            database.ChangeLog(log => log.ChangeSet("users").Sql("CREATE TABLE Users (Id INT PRIMARY KEY);"))
                .ShouldBeSameAs(database);
            Should.Throw<ArgumentException>(() => database.ChangeLog(log => log.ChangeSet("users")));
        });
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ChangeLog: Should say that the scaffold cannot run yet")]
    public async Task BuildAsync_WithChangeLog_ShouldSayThatItIsNotBuilt()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("changelog");
        builder.Options.RootPath = _path;
        builder.AddDatabase("app", database =>
            database.ChangeLog(log => log.ChangeSet("users").Sql("CREATE TABLE Users (Id INT PRIMARY KEY);")));

        // Act
        var error = await Should.ThrowAsync<NotImplementedException>(async () => await builder.BuildAsync());

        // Assert
        error.Message.ShouldContain("scaffold");
    }
}
