using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed partial class DocumentQueryTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - Scalar planning does not assume a compound array index contains empty arrays (#1530)")]
    public async Task Execute_TypedArrayIndexWithScalarPrefix_ShouldKeepCompleteScalarScan()
    {
        // Arrange.
        await using var engine = DocumentDatabaseEngine.Create("array-planning-boundary", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        await PutAsync(collection, session, "empty", "{\"tenant\":7,\"items\":[]}");
        await PutAsync(collection, session, "valued", "{\"tenant\":7,\"items\":[2]}");
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        try
        {
            await database.LockWriterAsync(writer, CancellationToken.None);
            var parent = database.Catalog.FindCollection("items", writer.Snapshot)!.Value.Id;
            await database.Catalog.CreateIndexAsync(parent, "ix", [DocumentIndexKey.Scalar("tenant"), DocumentIndexKey.DistinctArray("items")],
                false, false, writer, CancellationToken.None);
            await database.Coordinator.CommitAsync(writer);
        }
        finally { if (writer.State == TransactionState.Active) { await database.Coordinator.RollbackAsync(writer); } }

        // Act.
        const string query = "SELECT META().id AS id FROM items WHERE tenant = 7";
        var rows = await RowsAsync(session, query);

        // Assert: array-aware planning follows in OQ-I2; a scalar prefix alone is incomplete.
        rows.Select(row => row.GetString(0)).ShouldBe(["empty", "valued"]);
        (await PlanAsync(database, query)).Access.ShouldBeOfType<DocumentScanPath>();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Composite seeks equal scans over randomized mixed shapes (#1135)")]
    [InlineData(1135, false)]
    [InlineData(2026, false)]
    [InlineData(7919, false)]
    [InlineData(1135, true)]
    [InlineData(2026, true)]
    [InlineData(7919, true)]
    public async Task Execute_RandomCompositePredicates_ShouldEqualScanAsync(int seed, bool unique)
    {
        // Arrange: omitted properties, nulls, ordinal strings, numeric scales and shapes.
        await using var engine = DocumentDatabaseEngine.Create("composite-parity", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        var random = new Random(seed);
        string?[] values = [null, "null", "true", "false", "-1", "0", "1", "2", "2.0", "3", "''", "'x'", "'z'", "'😀'", "'\ue000'", "[2]", "{'v':2}"];
        for (int i = 0; i < 90; i++)
        {
            var members = new List<string>();
            foreach (string path in new[] { "a", "b", "c" })
            {
                string? value = unique && path == "c" ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) :
                    values[random.Next(unique ? values.Length - 2 : values.Length)];
                if (value is not null) { members.Add($"'{path}':{value}"); }
            }
            await session.ExecuteAsync($"INSERT INTO items (KEY, VALUE) VALUES ('{i:D3}', {{{string.Join(',', members)}}})", cancellationToken: CancellationToken.None);
        }
        foreach (var (id, json) in new[]
        {
            ("edge1", "{\"a\":1,\"b\":2,\"c\":9999}"),
            ("edge2", "{\"a\":1,\"b\":3,\"c\":10000}"),
            ("edge3", "{\"a\":\"😀\",\"b\":\"\",\"c\":10001}"),
            ("edge4", "{\"a\":\"😀\",\"b\":\"\ue000\",\"c\":10002}"),
            ("negative-equal", "{\"a\":-1,\"b\":-1,\"c\":10003}"),
            ("negative-lower", "{\"a\":-1,\"b\":-2,\"c\":10004}"),
            ("negative-upper", "{\"a\":-1,\"b\":0,\"c\":10005}")
        }) { await PutAsync(collection, session, id, json); }
        var predicates = new List<(string Text, bool Seek)>
        {
            ("a = 1 AND b <= 2", true), ("a = 1 AND b > 2", true),
            ("a > -1", true), ("a <= -1", true),
            ("a = -1 AND b <= -1", true), ("a = -1 AND b > -1", true),
            ("a = '😀' AND b >= ''", true), ("a = '😀' AND b <= '\ue000'", true),
            ("a >= '😀' AND a < '\ue000'", true),
            ("a = 1", true), ("a = 1 AND b > 2", true), ("a = @p AND b = 'x'", true),
            ("b = 2", false), ("a = 2.0 AND b <= 2 AND c > 1", true),
            ("a >= 1 AND a <= 'z'", true), ("a = 2 AND a = 3", true),
            ("a >= 3 AND a < 1", true), ("2 <= a AND b BETWEEN 1 AND 3", true),
            ("a BETWEEN 1 AND 3", true), ("a = 1 OR b = 2", false), ("a IN (1,2)", true),
            ("a IS MISSING", false), ("a IS NULL", false), ("a >= @q AND b <= 2", true),
            ("a = 2 AND b = 2 AND c <= 45", true), ("a = 2 AND b = 2 AND c > 45", true),
        };
        string[] operations = ["=", ">", ">=", "<", "<=", "IN", "IN"];
        string[] listed = ["-1", "0", "1", "2", "2.0", "3", "TRUE", "FALSE", "''", "'x'", "'😀'", "'\ue000'"];
        for (int i = 0; i < 42; i++)
        {
            string predicate = Condition("a");
            if (i % 2 == 0) { predicate += " AND " + Condition("b"); }
            if (i % 3 == 0) { predicate += " AND " + Condition("c"); }
            predicates.Add((predicate, true));
        }
        var parameters = new Dictionary<string, object?> { ["p"] = 1, ["q"] = 2L };
        var queries = predicates.Select(item => $"SELECT META().id AS id FROM items WHERE {item.Text}").ToArray();
        var baseline = new List<string?[]>();
        foreach (string query in queries) { baseline.Add((await RowsAsync(session, query, parameters)).Select(row => row.GetString(0)).ToArray()); }

        // Act / Assert: each key width must preserve every scan row, before and after DROP.
        foreach (string paths in (unique ? new[] { "a, b, c" } : new[] { "a", "a, b", "a, b, c" }))
        {
            await session.ExecuteAsync($"CREATE {(unique ? "UNIQUE " : "")}INDEX ix ON items ({paths})", cancellationToken: CancellationToken.None);
            for (int i = 0; i < queries.Length; i++)
            {
                (await RowsAsync(session, queries[i], parameters)).Select(row => row.GetString(0)).ShouldBe(baseline[i], $"seed={seed}; unique={unique}; paths={paths}; {queries[i]}");
                ((await PlanAsync(database, queries[i], parameters)).Access is DocumentIndexPath).ShouldBe(predicates[i].Seek);
            }
            await session.ExecuteAsync("DROP INDEX ix ON items", cancellationToken: CancellationToken.None);
            for (int i = 0; i < queries.Length; i++)
            { (await RowsAsync(session, queries[i], parameters)).Select(row => row.GetString(0)).ShouldBe(baseline[i], $"seed={seed}; after drop; {queries[i]}"); }
            // Only the full unique key is guaranteed distinct in this corpus.
            if (unique) { break; }
        }

        string Condition(string path)
        {
            string operation = operations[random.Next(operations.Length)];
            return $"{path} {operation} " + (operation != "IN" ? random.Next(-2, 4) :
                "(" + string.Join(", ", Enumerable.Range(0, random.Next(1, 6)).Select(_ => listed[random.Next(listed.Length)])) + ")");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Unique composite writes, nulls, missing keys and failed builds (#1135)")]
    public async Task Execute_UniqueCompositeIndex_ShouldEnforceImmediateConstraintsAsync()
    {
        // Arrange.
        await using var engine = DocumentDatabaseEngine.Create("unique", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("CREATE UNIQUE INDEX uq ON items (a, b)");
        await PutAsync(collection, session, "one", "{\"a\":1,\"b\":2.0}");

        // Act / Assert: equal normalized keys conflict; self-replacement succeeds.
        var error = await Should.ThrowAsync<DocumentConstraintViolationException>(async () =>
            await PutAsync(collection, session, "two", "{\"a\":1.00,\"b\":2}"));
        error.IndexName.ShouldBe("uq"); error.CollectionName.ShouldBe("items"); error.SqlState.ShouldBe("23505");
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD03020");
        error.Message.ShouldBe("Unique index 'uq' on collection 'items' rejects key (a, b) = (1.00, 2) held by document 'one' and duplicated by document 'two'.");
        await PutAsync(collection, session, "one", "{\"a\":1,\"b\":2}");
        foreach (string json in new[] { "{}", "{\"a\":1}", "{\"a\":null,\"b\":2}", "{\"a\":1,\"b\":null}" })
        {
            await PutAsync(collection, session, Guid.NewGuid().ToString("N"), json);
            await PutAsync(collection, session, Guid.NewGuid().ToString("N"), json);
        }
        foreach (string json in new[] { "{\"a\":1,\"b\":[]}", "{\"a\":{},\"b\":2}" })
        {
            var shape = await Should.ThrowAsync<DocumentConstraintViolationException>(async () => await PutAsync(collection, session, "bad", json));
            shape.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02021");
            shape.Message.ShouldContain("uq"); shape.Path.ShouldNotBeNull();
        }
        await using (var transaction = await session.BeginTransactionAsync())
        {
            await collection.DeleteAsync(session, "one", cancellationToken: CancellationToken.None);
            await PutAsync(collection, session, "replacement", "{\"a\":1,\"b\":2}");
            await transaction.CommitAsync(CancellationToken.None);
        }
        await using (var transaction = await session.BeginTransactionAsync())
        {
            await Should.ThrowAsync<DocumentConstraintViolationException>(async () => await PutAsync(collection, session, "bad", "{\"a\":1,\"b\":2}"));
            var aborted = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SELECT * FROM items"));
            aborted.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04101");
            await transaction.RollbackAsync(CancellationToken.None);
        }
        await session.ExecuteAsync("CREATE UNIQUE INDEX IF NOT EXISTS uq ON items (other)");
        await session.ExecuteAsync("DROP INDEX IF EXISTS absent ON items");
        await session.ExecuteAsync("DROP INDEX uq ON items");
        await PutAsync(collection, session, "duplicate", "{\"a\":1,\"b\":2}");
        await Should.ThrowAsync<DocumentConstraintViolationException>(async () => await session.ExecuteAsync("CREATE UNIQUE INDEX uq ON items (a,b)"));
        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        await session.ExecuteAsync("CREATE INDEX uq ON items (a,b)");
        await session.ExecuteAsync("CREATE UNIQUE INDEX IF NOT EXISTS uq ON items (a)");
        (await RowsAsync(session, "SELECT IS_UNIQUE FROM COHESION_SCHEMA.INDEXES")).Single().GetBoolean(0).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UNIQUE builds bound the JSON value list and exclude unrelated fields")]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    private async Task CreateIndexAsync_DuplicateKey_ShouldBoundDiagnosticAsync(int displayLength)
    {
        // The opening and closing JSON quotes count toward the limit.
        await using var engine = DocumentDatabaseEngine.Create("key-display", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        string value = "\"" + new string('x', displayLength - 2) + "\"";
        await PutAsync(collection, session, "second", $"{{\"k\":{value},\"secret\":\"hidden-2\"}}");
        await PutAsync(collection, session, "first", $"{{\"k\":{value},\"secret\":\"hidden-1\"}}");

        var error = await Should.ThrowAsync<DocumentConstraintViolationException>(async () =>
            await session.ExecuteAsync("CREATE UNIQUE INDEX uq ON items (k)", cancellationToken: CancellationToken.None));

        string shown = displayLength > 128 ? "\"" + new string('x', 126) + "…" : value;
        string expected = $"Unique index 'uq' on collection 'items' rejects key (k) = ({shown}) held by document 'first' and duplicated by document 'second'.";
        error.Message.ShouldBe(expected);
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD03020");
        diagnostic.Message.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UNIQUE diagnostics preserve the duplicate's JSON escape casing on writes and builds")]
    [InlineData(false)]
    [InlineData(true)]
    private async Task Execute_EquivalentJsonEscapes_ShouldShowDuplicateSpellingAsync(bool build)
    {
        // The ordinal string key decodes both hex spellings of the same character.
        const string holder = """{"ok":false,"profile":{"tag":"\u00e9\"\\\n"},"secret":"hidden-1"}""";
        const string duplicate = """{"ok":false,"profile":{"tag":"\u00E9\"\\\n"},"secret":"hidden-2"}""";
        const string ddl = "CREATE UNIQUE INDEX uq ON items (profile.tag, ok)";
        await using var engine = DocumentDatabaseEngine.Create("duplicate-spelling", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        if (build) { await PutAsync(collection, session, "two", duplicate); }
        else { await session.ExecuteAsync(ddl); }
        await PutAsync(collection, session, "one", holder);

        var error = await Should.ThrowAsync<DocumentConstraintViolationException>(async () =>
        {
            if (build) { await session.ExecuteAsync(ddl); }
            else { await PutAsync(collection, session, "two", duplicate); }
        });

        error.Message.ShouldBe("""Unique index 'uq' on collection 'items' rejects key (profile.tag, ok) = ("\u00E9\"\\\n", false) held by document 'one' and duplicated by document 'two'.""");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UNIQUE display cuts only between complete Unicode characters and JSON escapes")]
    [InlineData(125, "😀", "")]
    [InlineData(124, "😀", "😀")]
    [InlineData(125, "\\n", "")]
    [InlineData(125, "\\\\", "")]
    [InlineData(122, "\\u00e9", "")]
    [InlineData(120, "\\u00e9", "\\u00e9")]
    [InlineData(120, "\\uD83D\\uDE00", "")]
    private async Task PutAsync_DuplicateKey_ShouldKeepWholeCharactersAndEscapesAsync(int padding, string token, string retained)
    {
        // Leave either just enough space for the entire token or only part of it.
        await using var engine = DocumentDatabaseEngine.Create("duplicate-cut", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("CREATE UNIQUE INDEX uq ON items (k)");
        string prefix = "\"" + new string('x', padding);
        string json = "{\"k\":" + prefix + token + "z\"}";
        await PutAsync(collection, session, "one", json);

        var error = await Should.ThrowAsync<DocumentConstraintViolationException>(async () =>
            await PutAsync(collection, session, "two", json));

        error.Message.ShouldBe($"Unique index 'uq' on collection 'items' rejects key (k) = ({prefix}{retained}…) held by document 'one' and duplicated by document 'two'.");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - UNIQUE display bounds the joined values and keeps every path")]
    private async Task CreateIndexAsync_LongPaths_ShouldBoundOnlyJoinedValuesAsync()
    {
        await using var engine = DocumentDatabaseEngine.Create("duplicate-paths", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        string path = new string('p', 129);
        string value = new string('x', 122);
        string json = $"{{\"active\":true,\"{path}\":\"{value}\"}}";
        await PutAsync(collection, session, "one", json);
        await PutAsync(collection, session, "two", json);

        var error = await Should.ThrowAsync<DocumentConstraintViolationException>(async () =>
            await session.ExecuteAsync($"CREATE UNIQUE INDEX uq ON items ({path}, active)"));

        error.Message.ShouldBe($"Unique index 'uq' on collection 'items' rejects key ({path}, active) = (\"{value}\", t…) held by document 'one' and duplicated by document 'two'.");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - UNIQUE diagnostics reuse the cursor budget for the duplicate document")]
    private async Task CreateIndexAsync_DuplicateKey_ShouldReuseCursorBudgetAsync()
    {
        // The large document and the largest 64 cursor keys each fit the grant separately.
        await using var engine = DocumentDatabaseEngine.Create("duplicate-budget", new() { StatementMemoryBudget = 64 * 1024 });
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        await PutAsync(collection, session, "one", "{\"k\":1}");
        await PutAsync(collection, session, "two", "{\"k\":1.00e+0,\"other\":\"" + new string('x', 20000) + "\"}");
        string prefix = new string('x', 120);
        for (int i = 0; i < 64; i++)
        {
            await PutAsync(collection, session, $"z{i}", $"{{\"k\":\"{prefix}{i}\"}}");
        }

        var error = await Should.ThrowAsync<DocumentConstraintViolationException>(async () =>
            await session.ExecuteAsync("CREATE UNIQUE INDEX uq ON items (k)"));

        error.Message.ShouldBe("Unique index 'uq' on collection 'items' rejects key (k) = (1.00e+0) held by document 'one' and duplicated by document 'two'.");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - A duplicate precedes an earlier invalid UNIQUE key without publishing the tree")]
    [InlineData(false)]
    [InlineData(true)]
    private async Task CreateIndexAsync_InvalidKeyFirst_ShouldReportDuplicateAsync(bool oversized)
    {
        await using var engine = DocumentDatabaseEngine.Create("duplicate-first", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        await PutAsync(collection, session, "a-invalid", oversized ? "{\"k\":\"" + new string('x', 400) + "\"}" : "{\"k\":[]}");
        await PutAsync(collection, session, "b", "{\"k\":1.00,\"active\":true}");
        await PutAsync(collection, session, "c", "{\"k\":1,\"active\":true}");

        const string ddl = "CREATE UNIQUE INDEX uq ON items (k,active)";
        var error = await Should.ThrowAsync<DocumentConstraintViolationException>(async () =>
            await session.ExecuteAsync(ddl, cancellationToken: CancellationToken.None));

        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD03020");
        error.Message.ShouldBe("Unique index 'uq' on collection 'items' rejects key (k, active) = (1, true) held by document 'b' and duplicated by document 'c'.");
        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();

        // With the duplicate gone the same build must still refuse the invalid key.
        await collection.DeleteAsync(session, "c", cancellationToken: CancellationToken.None);
        var invalid = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(ddl, cancellationToken: CancellationToken.None));
        invalid.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(oversized ? "CD02026" : "CD02021");
        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Composite choice ranks equality, range, uniqueness and name (#1135)")]
    public async Task Plan_CompetingIndexes_ShouldChooseLongestEqualityPrefixAsync()
    {
        // Arrange.
        await using var engine = DocumentDatabaseEngine.Create("choice", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        foreach (string ddl in new[] { "CREATE INDEX a_single ON items (a)", "CREATE INDEX b_pair ON items (a,b)",
            "CREATE INDEX a_triple ON items (a,b,c)", "CREATE UNIQUE INDEX z_unique ON items (a,b)" })
        { await session.ExecuteAsync(ddl); }

        // Act / Assert.
        ((await PlanAsync(database, "SELECT * FROM items WHERE a = 1 AND b = 2")).Access as DocumentIndexPath)!.Index.Name.ShouldBe("z_unique");
        ((await PlanAsync(database, "SELECT * FROM items WHERE a = 1 AND b = 2 AND c > 3")).Access as DocumentIndexPath)!.Index.Name.ShouldBe("a_triple");
        ((await PlanAsync(database, "SELECT * FROM items WHERE a = 1 AND b > 2")).Access as DocumentIndexPath)!.Index.Name.ShouldBe("z_unique");
        (await PlanAsync(database, "SELECT * FROM items WHERE b = 2")).Access.ShouldBeOfType<DocumentScanPath>();
        var detail = await RowsAsync(session, "EXPLAIN SELECT * FROM items WHERE a = 1 AND b = 2 AND c <= 3");
        detail.Single(row => row.GetString(2) == "IndexSeek").GetString(5).ShouldBe("a = 1 AND b = 2 AND c <= 3; estimate_kind=exact_index_entries; probe_entries=0; probe_pages=1");
        var cap = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"CREATE INDEX too_wide ON items ({string.Join(',', Enumerable.Range(0,33).Select(i => "p" + i))})"));
        cap.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD00009");
    }
    [Fact(DisplayName = "Cohesion Test [Documents] - UNIQUE DML failures roll back every index and document (#1135)")]
    public async Task Execute_MultirowUniqueViolation_ShouldRollbackWholeStatementAsync()
    {
        // Arrange.
        await using var engine = DocumentDatabaseEngine.Create("unique-dml", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("CREATE UNIQUE INDEX uq ON items (a,b)");
        await session.ExecuteAsync("CREATE INDEX lookup ON items (b,a)");

        // Act / Assert: the first INSERT is also undone when the second violates uniqueness.
        await Should.ThrowAsync<DocumentConstraintViolationException>(async () => await session.ExecuteAsync(
            "INSERT INTO items (KEY, VALUE) VALUES ('a', {'a':1,'b':2}), ('b', {'a':1,'b':2})"));
        (await RowsAsync(session, "SELECT * FROM items WHERE a = 1 AND b = 2")).ShouldBeEmpty();
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a', {'a':1,'b':2}), ('b', {'a':2,'b':2})");
        await Should.ThrowAsync<DocumentConstraintViolationException>(async () => await session.ExecuteAsync("UPDATE items SET a = 3 - a"));
        (await RowsAsync(session, "SELECT a FROM items WHERE b = 2 ORDER BY a")).Select(row => (decimal)row.GetValue(0)!).ShouldBe([1m,2m]);
        await Should.ThrowAsync<DocumentConstraintViolationException>(async () => await session.ExecuteAsync(
            "UPSERT INTO items (KEY, VALUE) VALUES ('a', {'a':3,'b':2}), ('c', {'a':2,'b':2})"));
        (await RowsAsync(session, "SELECT a FROM items WHERE b = 2 ORDER BY a")).Select(row => (decimal)row.GetValue(0)!).ShouldBe([1m,2m]);
        (await RowsAsync(session, "SELECT * FROM items WHERE a = 3")).ShouldBeEmpty();
        await session.ExecuteAsync("UPDATE items SET a = a + 10 WHERE b = 2");
        await session.ExecuteAsync("DELETE FROM items WHERE a = 11 AND b = 2");
        (await RowsAsync(session, "SELECT a FROM items WHERE b = 2")).ShouldHaveSingleItem().GetValue(0).ShouldBe(12m);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Composite oversized keys fail before publication (#1135)")]
    public async Task Execute_CompositeKeyTooLarge_ShouldPreserveDefinitionsAndDocumentsAsync()
    {
        // Arrange.
        await using var engine = DocumentDatabaseEngine.Create("wide", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        string large = "{\"a\":\"" + new string('x', 300) + "\",\"b\":\"" + new string('y', 300) + "\"}";
        await PutAsync(collection, session, "a", large);

        // Act / Assert.
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("CREATE INDEX ix ON items (a,b)"));
        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        await collection.DeleteAsync(session, "a");
        await session.ExecuteAsync("CREATE INDEX ix ON items (a,b)");
        await PutAsync(collection, session, "a", "{\"a\":1,\"b\":2}");
        await Should.ThrowAsync<DatabaseException>(async () => await PutAsync(collection, session, "a", large));
        (await RowsAsync(session, "SELECT a FROM items WHERE a = 1 AND b = 2")).ShouldHaveSingleItem().GetValue(0).ShouldBe(1m);
        foreach (string value in new[] { "[]", "{}" })
        {
            await session.ExecuteAsync("DROP INDEX ix ON items");
            await PutAsync(collection, session, "a", "{\"a\":1,\"b\":" + value + "}");
            var error = await Should.ThrowAsync<DocumentConstraintViolationException>(async () => await session.ExecuteAsync("CREATE UNIQUE INDEX ix ON items (a,b)"));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02021");
            (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
            await session.ExecuteAsync("CREATE INDEX ix ON items (a,b)");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Conditional DROP preserves ownership in autocommit and direct index ASTs enforce the path cap")]
    public async Task Execute_ConditionalIndexDdl_ShouldHonorOwnershipAndPathCapAsync()
    {
        // Arrange.
        await using var engine = DocumentDatabaseEngine.Create("index-ownership", new());
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("CREATE INDEX ix ON items (a,b)");
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var collection = database.Catalog.FindCollection("items", context.Snapshot).ShouldNotBeNull();
        await database.Catalog.SaveCollectionAsync(collection with { Owner = DatabaseObjectOwner.Schema, OwningSchema = "Sales" }, context);
        await database.Coordinator.CommitAsync(context);

        // Act / Assert.
        await session.ExecuteAsync("DROP INDEX IF EXISTS absent ON items");
        var ownership = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync("DROP INDEX IF EXISTS ix ON items"));
        ownership.Message.ShouldContain("Sales"); ownership.Message.ShouldContain("DROP INDEX");
        (await RowsAsync(session, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES")).ShouldHaveSingleItem().GetString(0).ShouldBe("ix");
        var path = new OqlPathExpression([new("a",null)]);
        var invalid = new OqlCreateIndexExpression("wide", "items", Enumerable.Repeat(path,33).ToArray(), false, false);
        var cap = Should.Throw<DatabaseException>(() => new DocumentPlanner(database.Catalog, context.Snapshot, null).Plan(invalid));
        cap.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD03022");
    }

}
