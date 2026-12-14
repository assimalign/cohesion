using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

public sealed class DocumentCatalogQueryWireTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Catalog queries use the transaction snapshot on both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_SystemCollections_ShouldReturnSnapshotRowsAndRejectWrites(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        var token = harness.Token;
        await using var connection = await harness.Client.ConnectAsync(token);
        await using var writer = await harness.Database.CreateSessionAsync(token);
        await connection.CreateCollectionAsync("items", token);
        await connection.CreateCollectionAsync("gone", token);
        await connection.ExecuteAsync("CREATE INDEX by_p ON items (p)", cancellationToken: token);
        await connection.PutAsync("items", "a",
            """{"p":1,"tag":[1,1,{"x":true},[null]],"nested":{"a.b":{}},"empty":[],"FIELD_PATH":"ok","":2}"""u8.ToArray(), cancellationToken: token);
        await connection.PutAsync("items", "b", """{"p":"two","tag":[1.5,{"x":false}]}"""u8.ToArray(), cancellationToken: token);
        await connection.ExecuteAsync("BEGIN ISOLATION LEVEL SNAPSHOT", cancellationToken: token);
        await writer.CreateCollectionAsync("late", token);
        await writer.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('later', {afterSnapshot:1})", cancellationToken: token);
        await connection.CreateCollectionAsync("created", token);
        await connection.PutAsync("created", "own", """{"own":true}"""u8.ToArray(), cancellationToken: token);
        await connection.DropCollectionAsync("gone", token);

        // Act
        var collections = await connection.QueryAsync("SELECT * FROM COHESION_SCHEMA.COLLECTIONS", cancellationToken: token);
        const string query = "SELECT * FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = @name";
        var fields = await connection.QueryAsync(query, new Dictionary<string, object?> { ["name"] = "items" }, token);

        // Assert
        collections.Documents.Select(row => row.GetProperty("COLLECTION_NAME").GetString()).ShouldBe(["created", "items"]);
        var items = collections.Documents[1];
        items.GetProperty("COLLECTION_CATALOG").GetString().ShouldBe("documents");
        items.GetProperty("OWNER").GetString().ShouldBe("Adhoc");
        items.GetProperty("OWNING_SCHEMA").ValueKind.ShouldBe(JsonValueKind.Null);
        items.GetProperty("INDEX_COUNT").GetInt32().ShouldBe(1);
        foreach (var row in fields.Documents)
        {
            row.GetProperty("COLLECTION_CATALOG").GetString().ShouldBe("documents");
            row.GetProperty("COLLECTION_NAME").GetString().ShouldBe("items");
            row.GetProperty("SAMPLED_DOCUMENTS").GetInt32().ShouldBe(2);
            row.GetProperty("IS_SAMPLE_COMPLETE").GetBoolean().ShouldBeTrue();
            row.GetProperty("IS_PATH_LIST_COMPLETE").GetBoolean().ShouldBeTrue();
        }
        fields.Documents.Select(row => (Path: row.GetProperty("FIELD_PATH").GetString(), Depth: row.GetProperty("FIELD_DEPTH").GetInt32(),
            Type: row.GetProperty("DATA_TYPE").GetString(), Count: row.GetProperty("DOCUMENT_COUNT").GetInt32())).ShouldBe(
        [
            ("FIELD_PATH", 1, "string", 1), ("['']", 1, "number", 1), ("empty", 1, "array", 1),
            ("nested", 1, "object", 1), ("nested.\"a.b\"", 2, "object", 1),
            ("p", 1, "number", 1), ("p", 1, "string", 1), ("tag", 1, "array", 2),
            ("tag[*]", 2, "array", 1), ("tag[*]", 2, "number", 2), ("tag[*]", 2, "object", 2),
            ("tag[*].x", 3, "boolean", 2), ("tag[*][*]", 3, "null", 1),
        ]);
        (await connection.QueryAsync("SELECT FIELD_PATH FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = 'created'",
            cancellationToken: token)).ShouldHaveSingleItem()[0].ShouldBe("own");
        await connection.ExecuteAsync("ROLLBACK", cancellationToken: token);
        (await connection.QueryAsync("SELECT COLLECTION_NAME FROM COHESION_SCHEMA.COLLECTIONS", cancellationToken: token))
            .Select(row => row[0]).ShouldBe(new object?[] { "gone", "items", "late" });
        (await connection.QueryAsync(query, new Dictionary<string, object?> { ["name"] = "items" }, token)).Documents
            .ShouldContain(row => row.GetProperty("FIELD_PATH").GetString() == "afterSnapshot");

        foreach (string name in new[] { "COHESION_SCHEMA.COLLECTIONS", "COHESION_SCHEMA.FIELDS" })
        {
            foreach (string statement in new[] { $"DELETE FROM {name}", $"CREATE INDEX ix ON {name}(x)", $"DROP COLLECTION {name}" })
            {
                var error = await Should.ThrowAsync<DocumentClientException>(async () => await connection.ExecuteAsync(statement, cancellationToken: token));
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04004");
            }
            var typed = await Should.ThrowAsync<DocumentClientException>(async () => await connection.CreateCollectionAsync(name, token));
            typed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04004");
        }
        (await connection.QueryAsync("SELECT COUNT(*) FROM COHESION_SCHEMA.COLLECTIONS", cancellationToken: token))
            .ShouldHaveSingleItem()[0].ShouldBe(3L);
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - FIELDS sample, depth and row bounds survive both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_BoundedFields_ShouldExposeCompletenessOverTheWire(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        var token = harness.Token;
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.CreateCollectionAsync("many", token);
        await connection.CreateCollectionAsync("wide", token);
        await connection.CreateCollectionAsync("deep", token);
        var values = new StringBuilder("[{\"id\":\"z\",\"body\":{\"outside\":1}}");
        for (int i = 999; i >= 0; i--) { values.Append(",{\"id\":\"a").Append(i).Append("\",\"body\":{\"inside\":1}}"); }
        using var parameter = JsonDocument.Parse(values.Append(']').ToString());
        await connection.ExecuteAsync("INSERT INTO many (KEY k, VALUE v) SELECT d.id AS k, d.body AS v FROM @docs AS d",
            new Dictionary<string, object?> { ["docs"] = parameter.RootElement }, token);
        var wide = new StringBuilder("{\"known\":0");
        for (int i = 0; i < 4096; i++) { wide.Append(",\"k").Append(i).Append("\":0"); }
        await connection.PutAsync("wide", "a", Encoding.UTF8.GetBytes(wide.Append('}').ToString()), cancellationToken: token);
        string deep = string.Concat(Enumerable.Repeat("{\"child\":", 16)) + "{\"hidden\":true}" + new string('}', 16);
        await connection.PutAsync("deep", "a", Encoding.UTF8.GetBytes(deep), cancellationToken: token);

        // Act / Assert
        var sample = (await connection.QueryAsync("SELECT * FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = 'many'",
            cancellationToken: token)).Documents.ShouldHaveSingleItem();
        sample.GetProperty("FIELD_PATH").GetString().ShouldBe("inside");
        sample.GetProperty("DOCUMENT_COUNT").GetInt32().ShouldBe(1000);
        sample.GetProperty("SAMPLED_DOCUMENTS").GetInt32().ShouldBe(1000);
        sample.GetProperty("IS_SAMPLE_COMPLETE").GetBoolean().ShouldBeFalse();
        var capped = await connection.QueryAsync("SELECT COUNT(*), IS_PATH_LIST_COMPLETE FROM COHESION_SCHEMA.FIELDS " +
            "WHERE COLLECTION_NAME = 'wide' GROUP BY IS_PATH_LIST_COMPLETE", cancellationToken: token);
        capped.ShouldHaveSingleItem().ToArray().ShouldBe(new object?[] { 4096L, false });
        var levels = await connection.QueryAsync("SELECT * FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = 'deep'",
            cancellationToken: token);
        levels.Documents.Select(row => row.GetProperty("FIELD_DEPTH").GetInt32()).ShouldBe(Enumerable.Range(1, 16));
        levels.Documents.Last().GetProperty("DATA_TYPE").GetString().ShouldBe("object");
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - FIELDS collection pushdown and coded budget failures work on both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_SamplingBudget_ShouldRefuseExhaustionAndKeepTheConnectionUsable(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp, configureEngine: builder =>
        {
            builder.Options.StatementWorkBudget = 1;
            builder.Options.StatementMemoryBudget = 32 * 1024;
        });
        var token = harness.Token;
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.CreateCollectionAsync("a", token);
        await connection.CreateCollectionAsync("b", token);
        await connection.PutAsync("a", "one", """{"number":1}"""u8.ToArray(), cancellationToken: token);
        await connection.PutAsync("b", "one", Encoding.UTF8.GetBytes("{\"big\":\"" + new string('x', 20_000) + "\"}"), cancellationToken: token);
        const string query = "SELECT FIELD_PATH FROM COHESION_SCHEMA.FIELDS";

        // Act / Assert
        (await connection.QueryAsync(query + " WHERE COLLECTION_NAME = 'a'", cancellationToken: token))
            .ShouldHaveSingleItem()[0].ShouldBe("number");
        var work = await Should.ThrowAsync<DocumentClientException>(async () => await connection.QueryAsync(query, cancellationToken: token));
        work.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05020");
        var memory = await Should.ThrowAsync<DocumentClientException>(async () =>
            await connection.QueryAsync(query + " WHERE COLLECTION_NAME = 'b'", cancellationToken: token));
        memory.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        (await connection.QueryAsync(query + " WHERE COLLECTION_NAME = 'a'", cancellationToken: token))
            .ShouldHaveSingleItem()[0].ShouldBe("number");
    }
}
