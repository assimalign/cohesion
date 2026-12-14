using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentCatalogQueryTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - COLLECTIONS: metadata and index counts follow the statement snapshot")]
    public async Task ExecuteAsync_Collections_ShouldIncludeOwnCreatesAndExcludeOwnDrops()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("collections-catalog", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        await using var observer = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("owned");
        await session.CreateCollectionAsync("dropped");
        await session.ExecuteAsync("CREATE INDEX by_name ON owned (name)");
        await session.ExecuteAsync("CREATE INDEX by_id ON owned (id)");
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var owned = database.Catalog.FindCollection("owned", context.Snapshot).ShouldNotBeNull();
        await database.Catalog.SaveCollectionAsync(owned with { Owner = DatabaseObjectOwner.Schema, OwningSchema = "Sales" }, context);
        await database.Coordinator.CommitAsync(context);
        await using var transaction = await session.BeginTransactionAsync();
        var created = await session.CreateCollectionAsync("created");
        await created.PutAsync(session, "mine", """{"uncommitted":true}"""u8.ToArray());
        await session.DropCollectionAsync("dropped");

        // Act
        var rows = await RowsAsync(session, "SELECT * FROM cohesion_schema.collections");
        session.LastQueryDocumentsRead.ShouldBe(0);

        // Assert
        var documents = rows.Select(row => row.GetValue(0).ShouldBeOfType<JsonElement>()).ToArray();
        documents.Select(row => row.GetProperty("COLLECTION_NAME").GetString()).ShouldBe(["created", "owned"]);
        documents[0].EnumerateObject().Select(property => property.Name)
            .ShouldBe(["COLLECTION_CATALOG", "COLLECTION_NAME", "OWNER", "OWNING_SCHEMA", "INDEX_COUNT"]);
        foreach (var row in documents) { row.GetProperty("COLLECTION_CATALOG").GetString().ShouldBe("inventory"); }
        documents[0].GetProperty("OWNER").GetString().ShouldBe("Adhoc");
        documents[0].GetProperty("OWNING_SCHEMA").ValueKind.ShouldBe(JsonValueKind.Null);
        documents[0].GetProperty("INDEX_COUNT").GetInt32().ShouldBe(0);
        documents[1].GetProperty("OWNER").GetString().ShouldBe("Schema");
        documents[1].GetProperty("OWNING_SCHEMA").GetString().ShouldBe("Sales");
        documents[1].GetProperty("INDEX_COUNT").GetInt32().ShouldBe(2);
        (await RowsAsync(session, "SELECT FIELD_PATH FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = 'created'"))
            .ShouldHaveSingleItem().GetString(0).ShouldBe("uncommitted");
        (await RowsAsync(observer, "SELECT COLLECTION_NAME FROM COHESION_SCHEMA.COLLECTIONS"))
            .Select(row => row.GetString(0)).ShouldBe(["dropped", "owned"]);
        await transaction.RollbackAsync();
        (await RowsAsync(session, "SELECT COLLECTION_NAME FROM COHESION_SCHEMA.COLLECTIONS"))
            .Select(row => row.GetString(0)).ShouldBe(["dropped", "owned"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - FIELDS: paths, JSON kinds and document counts describe a complete sample")]
    public async Task ExecuteAsync_FieldSample_ShouldRenderReadablePathsAndCountEachKindOncePerDocument()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("fields-catalog", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        await collection.PutAsync(session, "1", """
            {"p":1,"tags":[1,1.5,"x",{"part":5},[true,true],null],"emptyObject":{},"emptyArray":[],
             "nested":{"deep":{"":8,"true":9},"part":2},"a.b":11,"a":{"b":12},"q\"uote":13,"has space":14,
             "":15,"Name":16,"name":17,"é":18,"𐐀":19,"true":20,"tags[*]":21,"FIELD_PATH":22}
            """u8.ToArray());
        await collection.PutAsync(session, "2", """{"p":"two","tags":[2,{"part":6},false,{"part":7}],"nested":{"part":null}}"""u8.ToArray());
        const string query = "SELECT COLLECTION_CATALOG, COLLECTION_NAME, FIELD_PATH, FIELD_DEPTH, DATA_TYPE, " +
            "DOCUMENT_COUNT, SAMPLED_DOCUMENTS, IS_SAMPLE_COMPLETE, IS_PATH_LIST_COMPLETE FROM COHESION_SCHEMA.FIELDS";
        (string Path, int Depth, string Type, int Count)[] expected =
        [
            ("p", 1, "number", 1), ("p", 1, "string", 1),
            ("tags", 1, "array", 2), ("tags[*]", 2, "number", 2), ("tags[*]", 2, "string", 1),
            ("tags[*]", 2, "object", 2), ("tags[*].part", 3, "number", 2), ("tags[*]", 2, "array", 1),
            ("tags[*][*]", 3, "boolean", 1), ("tags[*]", 2, "boolean", 1), ("tags[*]", 2, "null", 1),
            ("emptyObject", 1, "object", 1), ("emptyArray", 1, "array", 1),
            ("nested", 1, "object", 2), ("nested.deep", 2, "object", 1),
            ("nested.deep['']", 3, "number", 1), ("nested.deep.true", 3, "number", 1),
            ("nested.part", 2, "number", 1), ("nested.part", 2, "null", 1),
            ("\"a.b\"", 1, "number", 1), ("a", 1, "object", 1), ("a.b", 2, "number", 1),
            ("\"q\"\"uote\"", 1, "number", 1), ("\"has space\"", 1, "number", 1),
            ("['']", 1, "number", 1), ("Name", 1, "number", 1), ("name", 1, "number", 1),
            ("é", 1, "number", 1), ("\"𐐀\"", 1, "number", 1), ("\"true\"", 1, "number", 1),
            ("\"tags[*]\"", 1, "number", 1), ("FIELD_PATH", 1, "number", 1),
        ];

        // Act
        var rows = await RowsAsync(session, query);

        // Assert
        foreach (var row in rows)
        {
            row.GetString(0).ShouldBe("inventory");
            row.GetString(1).ShouldBe("items");
            row.GetInt32(6).ShouldBe(2);
            row.GetBoolean(7).ShouldBeTrue();
            row.GetBoolean(8).ShouldBeTrue();
        }
        rows.Select(Field).ShouldBe(expected.OrderBy(row => row.Path, StringComparer.Ordinal).ThenBy(row => row.Type, StringComparer.Ordinal));
        (await RowsAsync(session, query)).Select(Field).ShouldBe(rows.Select(Field));
        foreach (var row in rows.Where(row => row.GetString(4) == "number"))
        {
            string path = row.GetString(2)!;
            if (path == "tags[*]" || path == "tags[*].part") { continue; }
            string expression = path == "['']" ? "d" + path : path;
            var values = await RowsAsync(session, "SELECT RAW " + expression + " FROM items d WHERE META(d).id = '1'");
            values.ShouldHaveSingleItem().IsNull(0).ShouldBeFalse(path);
            values[0].GetValue(0).ShouldBeOfType<decimal>();
        }
        (await RowsAsync(session, """SELECT RAW "a.b" FROM items d WHERE META(d).id = '1'"""))
            .ShouldHaveSingleItem().GetValue(0).ShouldBe(11m);
        (await RowsAsync(session, """SELECT RAW a.b FROM items d WHERE META(d).id = '1'"""))
            .ShouldHaveSingleItem().GetValue(0).ShouldBe(12m);

        static (string, int, string, int) Field(DatabaseRow row)
            => (row.GetString(2)!, row.GetInt32(3), row.GetString(4)!, row.GetInt32(5));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - FIELDS: the bounded sample uses ordinal identity order")]
    public async Task ExecuteAsync_OversizedCollection_ShouldSampleTheFirstDocumentIds()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("sample-bound", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        var inside = """{"inside":true}"""u8.ToArray();
        await using (var transaction = await session.BeginTransactionAsync())
        {
            await items.PutAsync(session, "z", """{"outside":1}"""u8.ToArray());
            for (int i = DocumentFieldSamples.SampleDocumentLimit - 1; i >= 0; i--)
            { await items.PutAsync(session, i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture), inside); }
            await transaction.CommitAsync();
        }
        const string query = "SELECT FIELD_PATH, DOCUMENT_COUNT, SAMPLED_DOCUMENTS, IS_SAMPLE_COMPLETE FROM COHESION_SCHEMA.FIELDS";

        // Act / Assert
        var bounded = (await RowsAsync(session, query)).ShouldHaveSingleItem();
        bounded.GetString(0).ShouldBe("inside");
        bounded.GetInt32(1).ShouldBe(DocumentFieldSamples.SampleDocumentLimit);
        bounded.GetInt32(2).ShouldBe(DocumentFieldSamples.SampleDocumentLimit);
        bounded.GetBoolean(3).ShouldBeFalse();
        session.LastQueryDocumentsRead.ShouldBe(DocumentFieldSamples.SampleDocumentLimit);
        await session.ExecuteAsync("DELETE FROM items WHERE META().id = 'z'");
        var complete = (await RowsAsync(session, query)).ShouldHaveSingleItem();
        complete.GetInt32(2).ShouldBe(DocumentFieldSamples.SampleDocumentLimit);
        complete.GetBoolean(3).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - FIELDS: only direct WHERE conjuncts reduce document reads")]
    [InlineData("COLLECTION_NAME = 'a' AND DATA_TYPE = 'number'", 2)]
    [InlineData("f.COLLECTION_NAME = @name", 2)]
    [InlineData("@name = f.COLLECTION_NAME", 2)]
    [InlineData("COLLECTION_NAME IN ('a', 'absent', 'a')", 2)]
    [InlineData("COLLECTION_NAME = 'a' AND COLLECTION_NAME = 'b'", 0)]
    [InlineData("COLLECTION_NAME = 'A'", 0)]
    [InlineData("COLLECTION_NAME = 'a' OR COLLECTION_NAME = 'b'", 5)]
    [InlineData("NOT (COLLECTION_NAME = 'b')", 5)]
    [InlineData("COLLECTION_NAME NOT IN ('b')", 5)]
    public async Task ExecuteAsync_CollectionPredicate_ShouldPushOnlyPlainConjuncts(string predicate, long reads)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("fields-pushdown", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        await SeedCollectionsAsync(session);
        const string select = "SELECT f.COLLECTION_NAME, f.FIELD_PATH, f.DOCUMENT_COUNT FROM COHESION_SCHEMA.FIELDS f WHERE ";
        var parameters = new Dictionary<string, object?> { ["name"] = "a" };

        // Act
        var rows = await RowsAsync(session, select + predicate, parameters);
        long pushedReads = session.LastQueryDocumentsRead;
        var residual = await RowsAsync(session, select + "(" + predicate + ") OR FALSE", parameters);

        // Assert
        pushedReads.ShouldBe(reads);
        session.LastQueryDocumentsRead.ShouldBe(5);
        rows.Select(Cells).ShouldBe(residual.Select(Cells));
        var plan = await RowsAsync(session, "EXPLAIN " + select + predicate, parameters);
        var source = plan.Single(row => row.GetString(2) == "SystemCollection");
        source.GetString(3).ShouldBe("COHESION_SCHEMA.FIELDS");
        source.GetString(5)!.Contains("collection_filter=", StringComparison.Ordinal).ShouldBe(reads < 5);
        session.LastQueryDocumentsRead.ShouldBe(0);

        static (string?, string?, int) Cells(DatabaseRow row) => (row.GetString(0), row.GetString(1), row.GetInt32(2));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - FIELDS: joins, subqueries and UNNEST retain ordinary binding")]
    public async Task ExecuteAsync_FieldSources_ShouldHonorScopeAndJoinConditions()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("fields-sources", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        await SeedCollectionsAsync(session);
        var lookup = await session.CreateCollectionAsync("lookup");
        await lookup.PutAsync(session, "a", """{"label":"match"}"""u8.ToArray());

        // Act / Assert: the join key's predicate must leave the entire left input observable.
        const string join = "SELECT RAW l.label FROM COHESION_SCHEMA.FIELDS f " +
            "JOIN lookup l ON META(l).id = CASE WHEN f.COLLECTION_NAME = 'a' THEN f.COLLECTION_NAME ELSE NULL END";
        (await RowsAsync(session, join)).ShouldHaveSingleItem().GetString(0).ShouldBe("match");
        session.LastQueryDocumentsRead.ShouldBe(7); // Six sampled documents and one key lookup.
        (await RowsAsync(session, join + " WHERE f.COLLECTION_NAME = 'a'")).ShouldHaveSingleItem().GetString(0).ShouldBe("match");
        session.LastQueryDocumentsRead.ShouldBe(3);
        (await RowsAsync(session, "SELECT RAW q FROM (SELECT RAW FIELD_PATH FROM COHESION_SCHEMA.FIELDS " +
            "WHERE COLLECTION_NAME = 'a') q")).ShouldHaveSingleItem().GetString(0).ShouldBe("fromA");
        (await RowsAsync(session, "SELECT RAW n FROM COHESION_SCHEMA.FIELDS f UNNEST [f.FIELD_PATH] n " +
            "WHERE f.COLLECTION_NAME = 'a'")).ShouldHaveSingleItem().GetString(0).ShouldBe("fromA");
        (await RowsAsync(session, "SELECT RAW f.COLLECTION_NAME FROM COHESION_SCHEMA.FIELDS f UNNEST ['a'] COLLECTION_NAME " +
            "WHERE COLLECTION_NAME = 'a'")).Select(row => row.GetString(0)).ShouldBe(["a", "b", "lookup"]);
        session.LastQueryDocumentsRead.ShouldBe(6);
        var captured = await RowsAsync(session, "SELECT RAW (SELECT RAW f.COLLECTION_NAME FROM COHESION_SCHEMA.FIELDS f " +
            "WHERE COLLECTION_NAME = 'a') FROM ['a'] AS COLLECTION_NAME");
        captured.ShouldHaveSingleItem().GetValue(0).ShouldBeOfType<JsonElement>().EnumerateArray()
            .Select(item => item.GetString()).ShouldBe(["a", "b", "lookup"]);
        session.LastQueryDocumentsRead.ShouldBe(6);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - FIELDS: depth limits report the container at the boundary")]
    public async Task ExecuteAsync_DeepSample_ShouldStopAtTheLastVisibleContainer()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("fields-depth", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        int depth = DocumentFieldSamples.SampleDepthLimit;
        string content = string.Concat(Enumerable.Repeat("{\"node\":", depth)) + "{\"hidden\":null}" + new string('}', depth);
        await items.PutAsync(session, "one", Encoding.UTF8.GetBytes(content));

        // Act
        var rows = await RowsAsync(session, "SELECT FIELD_DEPTH, DATA_TYPE, IS_PATH_LIST_COMPLETE FROM COHESION_SCHEMA.FIELDS");

        // Assert
        rows.Select(row => row.GetInt32(0)).ShouldBe(Enumerable.Range(1, depth));
        foreach (var row in rows)
        {
            row.GetString(1).ShouldBe("object");
            row.GetBoolean(2).ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - FIELDS: a wide document reaches the row cap and known paths keep counting")]
    public async Task ExecuteAsync_WideSample_ShouldBoundPathsAndKeepExistingCounts()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("fields-width", new() { StatementMemoryBudget = 16 * 1024 * 1024 });
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        var wide = new StringBuilder("{\"shared\":[1,2]");
        for (int i = 0; i < 100_000; i++) { wide.Append(",\"k").Append(i).Append("\":0"); }
        wide.Append('}');
        await items.PutAsync(session, "first", Encoding.UTF8.GetBytes(wide.ToString()));
        await items.PutAsync(session, "second", """{"shared":[3,3,"ignored kind"],"new":true}"""u8.ToArray());

        // Act
        var rows = await RowsAsync(session, "SELECT FIELD_PATH, DATA_TYPE, DOCUMENT_COUNT, SAMPLED_DOCUMENTS, " +
            "IS_PATH_LIST_COMPLETE FROM COHESION_SCHEMA.FIELDS");

        // Assert
        rows.Count.ShouldBe(DocumentFieldSamples.SampleRowLimit);
        foreach (var row in rows)
        {
            row.GetInt32(3).ShouldBe(2);
            row.GetBoolean(4).ShouldBeFalse();
        }
        var elements = rows.Single(row => row.GetString(0) == "shared[*]");
        elements.GetString(1).ShouldBe("number");
        elements.GetInt32(2).ShouldBe(2);
        rows.ShouldNotContain(row => row.GetString(0) == "new");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - FIELDS: work and memory exhaustion keep their coded refusals")]
    [InlineData(1, 65536, 1, "CD05020")]
    [InlineData(5000, 4096, 0, "CD05018")]
    public async Task ExecuteAsync_SampleBudgetExceeded_ShouldRefuseBeforeTheNextRead(int work, int memory, long reads, string code)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("fields-budget", new()
        {
            StatementWorkBudget = work,
            StatementMemoryBudget = memory,
        });
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        byte[] content = Encoding.UTF8.GetBytes("{\"payload\":\"" + new string('x', 2048) + "\"}");
        await items.PutAsync(session, "a", content);
        await items.PutAsync(session, "b", content);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SELECT * FROM COHESION_SCHEMA.FIELDS"));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        session.LastQueryDocumentsRead.ShouldBe(reads);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - FIELDS: cancellation releases grants and stops the next document read")]
    public async Task ExecuteAsync_CancellationWhileCounting_ShouldReleaseReservations()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        await using var engine = DocumentDatabaseEngine.Create("fields-cancel", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var session = await database.CreateSessionAsync();
        await SeedCollectionsAsync(session);
        var request = DocumentQueryRequest.FromOql("SELECT * FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = 'a'");

        // Act / Assert
        await database.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(cancellation.Token);
            memory.RetentionObserved = () =>
            {
                if (session.LastQueryDocumentsRead == 1) { cancellation.Cancel(); }
            };
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, cancellation.Token));
            session.LastQueryDocumentsRead.ShouldBe(1);
            memory.Bytes.ShouldBe(0);
            return true;
        }, CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - FIELDS: commits after statement admission cannot change the sample")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_AfterConcurrentCommit_ShouldKeepTheAdmittedSnapshot(bool readCommitted)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("fields-snapshot", new());
        var database = await engine.CreateDatabaseAsync("inventory");
        await using var reader = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        var items = await writer.CreateCollectionAsync("items");
        await items.PutAsync(writer, "a", """{"original":true}"""u8.ToArray());
        await using var transaction = readCommitted ? await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted) : null;
        var request = DocumentQueryRequest.FromOql("SELECT FIELD_PATH FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = 'items'");

        // Act: the reader holds its statement snapshot before the writer publishes either version.
        var rows = await database.RunAsync(reader, async operation =>
        {
            await writer.ExecuteAsync("UPSERT INTO items (KEY, VALUE) VALUES ('a', {changed:1}), ('b', {inserted:1})");
            return await ReadAsync(await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, CancellationToken.None));
        }, CancellationToken.None);

        // Assert
        rows.ShouldHaveSingleItem().GetString(0).ShouldBe("original");
        (await RowsAsync(reader, "SELECT FIELD_PATH FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = 'items'"))
            .Select(row => row.GetString(0)).ShouldBe(["changed", "inserted"]);
        if (transaction is not null) { await transaction.CommitAsync(); }
    }

    private static async Task SeedCollectionsAsync(DocumentDatabaseSession session)
    {
        await session.CreateCollectionAsync("b");
        await session.CreateCollectionAsync("a");
        await session.ExecuteAsync("INSERT INTO a (KEY, VALUE) VALUES ('a1', {fromA:1}), ('a2', {fromA:2})");
        await session.ExecuteAsync("INSERT INTO b (KEY, VALUE) VALUES ('b1', {fromB:1}), ('b2', {fromB:2}), ('b3', {fromB:3})");
    }

    private static async Task<List<DatabaseRow>> RowsAsync(DocumentDatabaseSession session, string query,
        IReadOnlyDictionary<string, object?>? parameters = null)
        => await ReadAsync(await session.ExecuteAsync(query, parameters, CancellationToken.None));

    private static async Task<List<DatabaseRow>> ReadAsync(DatabaseResult result)
    {
        await using var rows = (DatabaseResultSet)result;
        var output = new List<DatabaseRow>();
        await foreach (var row in rows.GetRowsAsync(CancellationToken.None)) { output.Add(row); }
        return output;
    }
}
