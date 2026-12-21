using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlAlterColumnDomainTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Domain lookup resolves quoted and bare DDL to the same registration")]
    public async Task Resolve_QuotedAndBareDomainNames_ShouldUseTheSameRegistration()
    {
        // Arrange
        var domain = SqlType.CreateDomain("type", SqlType.Integer);
        var builder = SqlDatabaseEngine.CreateBuilder("domains");
        builder.Types.Add(domain);
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("orders", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        await session.ExecuteAsync("CREATE TABLE Orders (a type, b TYPE, c \"Type\", d \"TYPE\")", cancellationToken: CancellationToken.None);

        // Assert
        engine.Types.Resolve("TYPE", out _).ShouldBeSameAs(domain);
        engine.Types.Resolve("\"Type\"", out _).ShouldBeSameAs(domain);
        database.Catalog.TryGetTable("dbo", "Orders", out var table).ShouldBeTrue();
        table.Columns.Select(column => column.DomainName).ShouldBe(["type", "type", "type", "type"]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Reserved ALTER COLUMN actions cannot name domains in registrations or SQL")]
    [InlineData("set")]
    [InlineData("SET")]
    [InlineData("Set")]
    [InlineData("drop")]
    [InlineData("DROP")]
    [InlineData("Drop")]
    [InlineData("add")]
    [InlineData("ADD")]
    [InlineData("Add")]
    [InlineData("restart")]
    [InlineData("RESTART")]
    [InlineData("Restart")]
    public async Task CreateDomain_ReservedAlterColumnAction_ShouldRefuseRegistrationAndDdl(string name)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("domains");

        // Act
        var native = Should.Throw<ArgumentException>(() => builder.Types.Add(SqlType.CreateDomain(name, SqlType.Integer)));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("orders", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var bare = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"CREATE DOMAIN {name} AS INT", cancellationToken: CancellationToken.None));
        var quoted = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"CREATE DOMAIN \"{name}\" AS INT", cancellationToken: CancellationToken.None));

        // Assert
        native.ParamName.ShouldBe("name");
        native.Message.ShouldContain("SQL keyword", Case.Sensitive);
        // Bare SET is a statement boundary. All other spellings reach domain validation.
        string[] bareCodes = name.Equals("SET", StringComparison.OrdinalIgnoreCase)
            ? ["CS00003", "CS00003", "CS00009"] : ["CS03301"];
        bare.Diagnostics.Select(item => item.Code).ShouldBe(bareCodes);
        quoted.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03301");
        database.Catalog.Domains.ShouldBeEmpty();
    }
}
