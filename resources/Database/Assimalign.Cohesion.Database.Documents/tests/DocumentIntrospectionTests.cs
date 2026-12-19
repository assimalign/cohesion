using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentIntrospectionTests
{
    [Fact]
    public async Task Index_definitions_are_queryable_documents_and_follow_catalog_ddl()
    {
        await using var engine = DocumentDatabaseEngine.Create("document-engine", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        await session.ExecuteAsync("CREATE INDEX by_city ON items (addresses[0]['postal-code'])");
        await session.ExecuteAsync("CREATE INDEX by_name ON items (name)");

        var rows = await RowsAsync(session, "SELECT i.INDEX_NAME, i.PATH, i.IS_UNIQUE FROM COHESION_SCHEMA.INDEXES AS i WHERE i.COLLECTION_NAME = @collection ORDER BY i.INDEX_NAME",
            new Dictionary<string, object?> { ["collection"] = "items" });
        rows.Select(row => row.GetString(0)).ShouldBe(["by_city", "by_name"]);
        rows[0].GetString(1).ShouldBe("addresses[0]['postal-code']");
        rows[0].GetBoolean(2).ShouldBeFalse();
        var whole = (JsonElement)(await RowsAsync(session, "SELECT * FROM cohesion_schema.indexes WHERE INDEX_NAME = 'by_city'"))
            .Single().GetValue(0)!;
        whole.EnumerateObject().Select(property => property.Name).ShouldBe(
            ["COLLECTION_CATALOG", "COLLECTION_NAME", "INDEX_NAME", "PATH", "PATHS", "IS_UNIQUE", "INCLUDE_MISSING", "INDEX_KIND", "ANALYZER", "DIMENSION", "SIMILARITY", "MIN", "MAX", "BITS"]);
        whole.GetProperty("COLLECTION_CATALOG").GetString().ShouldBe("inventory");
        whole.GetProperty("COLLECTION_NAME").GetString().ShouldBe("items");
        whole.GetProperty("INCLUDE_MISSING").GetBoolean().ShouldBeFalse();
        whole.GetProperty("INDEX_KIND").GetString().ShouldBe("BTREE");
        whole.GetProperty("ANALYZER").ValueKind.ShouldBe(JsonValueKind.Null);
        whole.GetProperty("DIMENSION").ValueKind.ShouldBe(JsonValueKind.Null);
        whole.GetProperty("SIMILARITY").ValueKind.ShouldBe(JsonValueKind.Null);
        whole.GetProperty("MIN").ValueKind.ShouldBe(JsonValueKind.Null);
        whole.GetProperty("MAX").ValueKind.ShouldBe(JsonValueKind.Null);
        whole.GetProperty("BITS").ValueKind.ShouldBe(JsonValueKind.Null);
        var groups = await RowsAsync(session, "SELECT COLLECTION_NAME, COUNT(*) AS total FROM COHESION_SCHEMA.INDEXES GROUP BY COLLECTION_NAME HAVING COUNT(*) > 1 ORDER BY total");
        groups.Single().GetInt32(1).ShouldBe(2);

        await session.ExecuteAsync("DROP INDEX by_city ON items");
        (await RowsAsync(session, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES")).Single().GetString(0).ShouldBe("by_name");
        await session.DropCollectionAsync("items");
        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.OBJECT_OWNERSHIP")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Ownership_reports_the_collection_authority_without_inventing_index_ownership()
    {
        await using var engine = DocumentDatabaseEngine.Create("document-engine", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("adhoc");
        await session.CreateCollectionAsync("owned");
        await session.ExecuteAsync("CREATE INDEX by_name ON owned (name)");
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var metadata = database.Catalog.FindCollection("owned", context.Snapshot).ShouldNotBeNull();
        await database.Catalog.SaveCollectionAsync(metadata with { Owner = DatabaseObjectOwner.Schema, OwningSchema = "Sales" }, context);
        await database.Coordinator.CommitAsync(context);

        var rows = await RowsAsync(session, "SELECT COLLECTION_CATALOG, COLLECTION_NAME, OBJECT_TYPE, OBJECT_NAME, OWNER, OWNING_SCHEMA FROM COHESION_SCHEMA.OBJECT_OWNERSHIP ORDER BY COLLECTION_NAME");
        rows.Count.ShouldBe(2);
        rows[0].GetString(0).ShouldBe("inventory");
        rows[0].GetString(1).ShouldBe("adhoc");
        rows[0].GetString(2).ShouldBe("COLLECTION");
        rows[0].GetString(3).ShouldBe("adhoc");
        rows[0].GetString(4).ShouldBe("Adhoc");
        rows[0].IsNull(5).ShouldBeTrue();
        rows[1].GetString(3).ShouldBe("owned");
        rows[1].GetString(4).ShouldBe("Schema");
        rows[1].GetString(5).ShouldBe("Sales");
        (await RowsAsync(session, "SELECT COLLECTION_NAME FROM COHESION_SCHEMA.OBJECT_OWNERSHIP WHERE OWNING_SCHEMA IS NULL"))
            .Single().GetString(0).ShouldBe("adhoc");
        var error = await Should.ThrowAsync<DatabaseObjectLockedException>(async () =>
            await session.ExecuteAsync("DROP INDEX by_name ON owned"));
        error.Message.ShouldContain(rows[1].GetString(5)!);

        var collections = new List<string>();
        await foreach (var collection in session.GetCollectionsAsync()) { collections.Add(collection.Name); }
        collections.ShouldBe(["adhoc", "owned"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Introspection: statement snapshots and own uncommitted API definitions remain visible")]
    public async Task ExecuteAsync_Introspection_ShouldUseStatementSnapshotAndSeeOwnApiDefinitions()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("document-engine", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var reader = await database.CreateSessionAsync();
        await reader.CreateCollectionAsync("items");
        await using var writer = await database.CreateSessionAsync();
        // Act / Assert
        await using (var transaction = await reader.BeginTransactionAsync())
        {
            await writer.ExecuteAsync("CREATE INDEX by_name ON items (name)");
            (await RowsAsync(reader, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
            await transaction.CommitAsync();
        }
        (await RowsAsync(reader, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES")).Single().GetString(0).ShouldBe("by_name");
        await using (var transaction = await reader.BeginTransactionAsync())
        {
            await reader.CreateCollectionAsync("temporary", CancellationToken.None);
            (await RowsAsync(reader, "SELECT COUNT(*) FROM COHESION_SCHEMA.OBJECT_OWNERSHIP")).Single().GetInt32(0).ShouldBe(2);
            (await RowsAsync(writer, "SELECT COUNT(*) FROM COHESION_SCHEMA.OBJECT_OWNERSHIP")).Single().GetInt32(0).ShouldBe(1);
            await transaction.RollbackAsync();
        }
        (await RowsAsync(reader, "SELECT COUNT(*) FROM COHESION_SCHEMA.OBJECT_OWNERSHIP")).Single().GetInt32(0).ShouldBe(1);
    }

    [Theory]
    [InlineData("COHESION_SCHEMA.INDEXES")]
    [InlineData("COHESION_SCHEMA.OBJECT_OWNERSHIP")]
    [InlineData("COHESION_SCHEMA.COLLECTIONS")]
    [InlineData("COHESION_SCHEMA.FIELDS")]
    public async Task System_collections_refuse_every_supported_mutation_with_a_stable_diagnostic(string name)
    {
        await using var engine = DocumentDatabaseEngine.Create("document-engine", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        string expected = $"System collection '{name}' is read-only.";
        foreach (string command in new[]
        {
            $"INSERT INTO {name} (KEY, VALUE) VALUES ('k', 1)",
            $"UPSERT INTO {name} (KEY, VALUE) VALUES ('k', 1)",
            $"UPDATE {name} SET x = 1",
            $"DELETE FROM {name}",
            $"MERGE INTO {name} AS t USING items AS s ON KEY s.k WHEN MATCHED THEN DELETE",
            $"CREATE COLLECTION IF NOT EXISTS {name}",
            $"DROP COLLECTION IF EXISTS {name}",
            $"CREATE INDEX injected ON {name.ToLowerInvariant()} (x)",
            $"DROP INDEX absent ON \"{name}\"",
        })
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(command));
            error.Message.ShouldBe(expected);
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04004");
        }
        (await Should.ThrowAsync<DatabaseException>(async () => await session.CreateCollectionAsync(name))).Message.ShouldBe(expected);
        (await Should.ThrowAsync<DatabaseException>(async () => await session.DropCollectionAsync(name))).Message.ShouldBe(expected);
        (await Should.ThrowAsync<DatabaseException>(async () => await session.CreateCollectionAsync(name.ToLowerInvariant()))).Message.ShouldBe(expected);
        (await Should.ThrowAsync<DatabaseException>(async () => await session.DropCollectionAsync(name.ToLowerInvariant()))).Message.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UPDATE: system collections remain read-only")]
    [InlineData("UPDATE COHESION_SCHEMA.OBJECT_OWNERSHIP SET OWNER = 'Adhoc'")]
    public async Task Execute_UpdateSystemCollection_ShouldRefuseMutationAsync(string query)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("document-engine", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));
        // Assert
        error.Message.ShouldBe("System collection 'COHESION_SCHEMA.OBJECT_OWNERSHIP' is read-only.");
    }

    [Fact]
    public async Task System_collections_are_database_scoped_even_when_collection_and_index_names_match()
    {
        await using var engine = DocumentDatabaseEngine.Create("document-engine", new());
        var own = await engine.CreateDatabaseAsync("own");
        var other = await engine.CreateDatabaseAsync("other");
        await using var ownSession = await own.CreateSessionAsync();
        await using var otherSession = await other.CreateSessionAsync();
        await ownSession.CreateCollectionAsync("items");
        await otherSession.CreateCollectionAsync("items");
        await otherSession.CreateCollectionAsync("private");
        await ownSession.ExecuteAsync("CREATE INDEX by_value ON items (ownValue)");
        await otherSession.ExecuteAsync("CREATE INDEX by_value ON items (otherValue)");
        var rows = await RowsAsync(ownSession, "SELECT COLLECTION_CATALOG, PATH FROM COHESION_SCHEMA.INDEXES");
        rows.Single().GetString(0).ShouldBe("own");
        rows.Single().GetString(1).ShouldBe("ownValue");
        (await RowsAsync(ownSession, "SELECT COLLECTION_NAME FROM COHESION_SCHEMA.OBJECT_OWNERSHIP")).Single().GetString(0).ShouldBe("items");
        (await RowsAsync(otherSession, "SELECT PATH FROM COHESION_SCHEMA.INDEXES")).Single().GetString(0).ShouldBe("otherValue");
        await Should.ThrowAsync<DatabaseParseException>(async () => await ownSession.ExecuteAsync("SELECT * FROM other.COHESION_SCHEMA.INDEXES"));
    }

    private static async Task<List<DatabaseRow>> RowsAsync(DocumentDatabaseSession session, string query, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, parameters);
        var rows = new List<DatabaseRow>();
        await foreach (var row in result.GetRowsAsync()) { rows.Add(row); }
        return rows;
    }
}
