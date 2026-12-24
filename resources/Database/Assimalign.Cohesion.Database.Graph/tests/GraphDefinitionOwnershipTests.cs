using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphDefinitionOwnershipTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "graph-ownership-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }

    private GraphDatabaseEngineBuilder Builder()
    {
        var builder = GraphDatabaseEngine.CreateBuilder("inventory");
        builder.Options.RootPath = _root;
        return builder;
    }

    private ValueTask<GraphDatabaseEngine> ApplyAsync(params string[] statements)
        => Builder().AddDatabase("shop", database =>
            database.Script((_, _) => ValueTask.FromResult<IReadOnlyList<string>>(statements))).BuildAsync(TestTimeout.Token());

    [Theory(DisplayName = "Cohesion Test [Graph] - Live DDL respects persisted ownership with and without a declaration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_Restart_ShouldProtectOnlyDeclaredDefinitions(bool declare)
    {
        // Arrange
        const string type = "ALTER CURRENT GRAPH TYPE SET {(:N => :Extra), (:N)-[:R =>]->(:N)}";
        await using (var first = await ApplyAsync(type,
            "CREATE INDEX prices FOR (n:Item) ON (n.price)",
            "CREATE CONSTRAINT code_required FOR (n:Item) REQUIRE n.code IS NOT NULL",
            "CREATE VECTOR INDEX vectors FOR ()-[r:Sale]-() ON r.v OPTIONS {dimension:2}",
            "CREATE CONSTRAINT dated FOR ()-[r:Order]-() REQUIRE r.date IS NOT NULL")) { }
        await using var engine = declare ? await ApplyAsync() : await Builder().BuildAsync(TestTimeout.Token());
        var database = await engine.OpenDatabaseAsync("shop");
        await using var session = await database.CreateSessionAsync();
        var before = await GraphStatements.RowsAsync(session, "SHOW OBJECT OWNERSHIP");
        long last = database.DataStorage.WriteAheadJournal.LastLsn;

        // Act / Assert
        foreach (var (statement, name, operation) in new[]
        {
            ("DROP INDEX prices", "prices", "DROP INDEX"),
            ("DROP CONSTRAINT code_required", "code_required", "DROP CONSTRAINT"),
            ("DROP LABEL Item", "prices", "DROP LABEL"),
            ("DROP RELATIONSHIP TYPE Sale", "vectors", "DROP RELATIONSHIP TYPE"),
            ("DROP RELATIONSHIP TYPE Order", "dated", "DROP RELATIONSHIP TYPE"),
            ("CREATE CONSTRAINT extra_key FOR (n:Extra) REQUIRE n.x IS NOT NULL", "N", "CREATE CONSTRAINT"),
            ("CREATE CONSTRAINT edge_key FOR ()-[r:R]-() REQUIRE r.x IS :: INT64", "R", "CREATE CONSTRAINT"),
            ("ALTER CURRENT GRAPH TYPE SET {}", "N", "ALTER CURRENT GRAPH TYPE"),
            ("ALTER CURRENT GRAPH TYPE DROP {()-[:R =>]->()}", "R", "ALTER CURRENT GRAPH TYPE"),
            ("ALTER CURRENT GRAPH TYPE ALTER {(:N =>)}", "N", "ALTER CURRENT GRAPH TYPE"),
        })
        {
            var error = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync(statement));
            (error.ObjectName, error.OwningSchema, error.Operation).ShouldBe((name, "shop", operation));
        }
        database.DataStorage.WriteAheadJournal.LastLsn.ShouldBe(last);
        (await GraphStatements.RowsAsync(session, "SHOW OBJECT OWNERSHIP")).ShouldBe(before);
        before.Count.ShouldBe(6);
        before.ShouldAllBe(row => Equals(row[6], "Schema") && Equals(row[7], "shop"));

        foreach (string statement in new[]
        {
            type, "ALTER CURRENT GRAPH TYPE ALTER {(:N => :Extra)}", "ALTER CURRENT GRAPH TYPE CLOSED",
            "ALTER CURRENT GRAPH TYPE OPEN", "CREATE LABEL Local", "CREATE RELATIONSHIP TYPE Local",
            "ALTER CURRENT GRAPH TYPE ADD {(:Local =>)}", "ALTER CURRENT GRAPH TYPE ALTER {(:Local => {p :: INT32})}",
            "ALTER CURRENT GRAPH TYPE DROP {(:Local =>)}",
            "CREATE CONSTRAINT local_rule FOR (n:Local) REQUIRE n.p IS :: INT64", "DROP CONSTRAINT local_rule",
            "CREATE INDEX local_ix FOR (n:Local) ON (n.p)", "DROP LABEL Local", "DROP RELATIONSHIP TYPE Local",
        })
        {
            (await session.ExecuteAsync(statement)).AffectedCount.ShouldBe(1);
        }
        (await GraphStatements.RowsAsync(session, "SHOW OBJECT OWNERSHIP")).ShouldBe(before);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Every index method is available on a declared element and protects its own owner")]
    [InlineData("INDEX ix FOR (n:N) ON (n.p)")]
    [InlineData("TEXT INDEX ix FOR (n:N) ON (n.p)")]
    [InlineData("FULLTEXT INDEX ix FOR (n:N|M) ON EACH [n.p]")]
    [InlineData("POINT INDEX ix FOR (n:N) ON (n.p)")]
    [InlineData("VECTOR INDEX ix FOR (n:N) ON n.p OPTIONS {dimension:2}")]
    public async Task ExecuteAsync_IndexOnDeclaredType_ShouldUseCreatingSessionAuthority(string index)
    {
        // Arrange
        await using (var engine = await ApplyAsync("ALTER CURRENT GRAPH TYPE SET {(:N =>)}"))
        {
            await using var live = await (await engine.OpenDatabaseAsync("shop")).CreateSessionAsync();
            await live.ExecuteAsync("CREATE " + index);
            (await GraphStatements.RowsAsync(live, "SHOW OBJECT OWNERSHIP")).Single(row => Equals(row[4], "INDEX"))[6].ShouldBe("Adhoc");
            await live.ExecuteAsync("DROP INDEX ix");
        }

        // Act
        await using var second = await ApplyAsync("CREATE " + index);
        await using var session = await (await second.OpenDatabaseAsync("shop")).CreateSessionAsync();

        // Assert
        var rows = await GraphStatements.RowsAsync(session, "SHOW OBJECT OWNERSHIP");
        rows.Count.ShouldBe(2);
        var owned = rows.Single(row => Equals(row[4], "INDEX"));
        owned.ShouldBe(new object?[] { "shop", "LABEL", rows[0][2], "N", "INDEX", "ix", "Schema", "shop" });
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync("DROP INDEX ix"));
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Declaration ALTER takes only the listed members and checks only stronger rules")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildAsync_Alter_ShouldTakeOverOnlyListedElements(bool change)
    {
        // Arrange
        await using (var initial = await ApplyAsync())
        {
            await using var session = await (await initial.OpenDatabaseAsync("shop")).CreateSessionAsync();
            await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:N =>), (:M =>), (:N)-[:R =>]->(:M), (:M)-[:S =>]->(:N)}");
            await session.ExecuteAsync("INSERT (:N)-[:R]->(:M)");
        }
        string properties = change ? " {p :: INT64}" : "";
        var checkedEdges = new List<string>();

        // Act
        await using var engine = await Builder().AddDatabase("shop", database => database.Script((reader, _) =>
        {
            reader.Database.Catalog.BeforeGraphTypeValidation = checkedEdges.Add;
            return ValueTask.FromResult<IReadOnlyList<string>>(
                ["ALTER CURRENT GRAPH TYPE ALTER {(:N =>" + properties + "), (:N)-[:R =>" + properties + "]->(:M)}"]);
        })).BuildAsync(TestTimeout.Token());
        await using var live = await (await engine.OpenDatabaseAsync("shop")).CreateSessionAsync();

        // Assert
        checkedEdges.ShouldBe(change ? new[] { "R" } : []);
        var rows = await GraphStatements.RowsAsync(live, "SHOW OBJECT OWNERSHIP");
        rows.Select(row => (row[5], row[6])).ShouldBe(new (object?, object?)[]
        {
            ("M", "Adhoc"), ("N", "Schema"), ("R", "Schema"), ("S", "Adhoc"),
        });
        (await GraphStatements.CurrentAsync(live))!.Nodes.Single(node => node.Label == "N").Properties.Count.ShouldBe(change ? 1 : 0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Declaration SET changes several elements without taking an unchanged one")]
    public async Task BuildAsync_Set_ShouldKeepUnchangedOwnersAndAllowDeclaredDrops()
    {
        // Arrange
        await using (var first = await ApplyAsync("ALTER CURRENT GRAPH TYPE SET {(:Gone =>)}",
            "CREATE INDEX ix FOR (n:Item) ON (n.x)", "CREATE CONSTRAINT c FOR (n:Item) REQUIRE n.p IS NOT NULL"))
        {
            await using var session = await (await first.OpenDatabaseAsync("shop")).CreateSessionAsync();
            await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE ADD {(:Keep =>), (:Change =>)}");
            await session.ExecuteAsync("CREATE INDEX local FOR (n:Keep) ON (n.x)");
            await session.ExecuteAsync("CREATE CONSTRAINT local_c FOR (n:Keep) REQUIRE n.y IS :: INT64");
        }

        // Act
        await using var second = await ApplyAsync(
            "ALTER CURRENT GRAPH TYPE SET {(:Keep =>), (:Change => {p :: INT64}), (:Added =>)}",
            "DROP INDEX ix", "DROP CONSTRAINT c", "DROP LABEL Item",
            "DROP INDEX local", "CREATE INDEX local FOR (n:Keep) ON (n.x)",
            "DROP CONSTRAINT local_c", "CREATE CONSTRAINT local_c FOR (n:Keep) REQUIRE n.y IS :: INT64");
        await using var live = await (await second.OpenDatabaseAsync("shop")).CreateSessionAsync();

        // Assert
        var rows = await GraphStatements.RowsAsync(live, "SHOW OBJECT OWNERSHIP");
        rows.Select(row => (row[5], row[6])).ShouldBe(new (object?, object?)[]
        {
            ("Added", "Schema"), ("Change", "Schema"), ("Keep", "Adhoc"), ("local_c", "Schema"), ("local", "Schema"),
        });
        await live.ExecuteAsync("ALTER CURRENT GRAPH TYPE DROP {(:Keep =>)}");
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await live.ExecuteAsync("DROP LABEL Keep"));
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Only ad hoc and declaration bytes identify an object owner")]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    public void Decode_Ownership_ShouldRejectUnknownByte(int kind)
    {
        // Arrange
        var id = Guid.NewGuid();
        foreach (var owner in new[] { DatabaseObjectOwner.Adhoc, DatabaseObjectOwner.Schema })
        {
            CatalogRecord record = kind switch
            {
                4 => new(index: new(id, "X", "p"), owner: owner),
                5 => new(constraint: new(id, "X", "p", null), owner: owner),
                7 => new(nodeType: GraphNodeTypeDeclaration.Create("X"), owner: owner),
                _ => new(edgeType: GraphEdgeTypeDeclaration.Create("X", "N", "M"), owner: owner),
            };

            // Act
            var bytes = GraphCatalogCodec.Encode(record, TransactionSequence.None);
            var decoded = GraphCatalogCodec.Decode(bytes);

            // Assert
            bytes[39].ShouldBe((byte)owner);
            decoded.Owner.ShouldBe(owner);
            GraphCatalogCodec.Encode(decoded, TransactionSequence.None).ShouldBe(bytes);
            bytes[39] = 2;
            Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Decode(bytes))
                .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06006");
        }
    }
}
