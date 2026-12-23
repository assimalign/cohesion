using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentMergeExecutionTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: generated sources agree with sequential mutations on images, count and indexed content")]
    [InlineData(false, 1709)]
    [InlineData(true, 2063)]
    public async Task ExecuteAsync_GeneratedSources_ShouldMatchSequentialMutations(bool ansi, int seed)
    {
        // Arrange: unique source identities let independent UPDATE, DELETE and INSERT statements serve as an oracle.
        await using var engine = DocumentDatabaseEngine.Create("merge-oracle", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var random = new Random(seed);
        var source = new List<string>();
        var expectedRows = new List<(string Id, decimal Value)>();
        long expectedCount = 0;
        foreach (string name in new[] { "items", "expected" })
        {
            await session.CreateCollectionAsync(name, CancellationToken.None);
        }
        await session.ExecuteAsync("CREATE INDEX ix_n ON items (n)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX ix_group ON items (g)", cancellationToken: CancellationToken.None);
        foreach (int i in Enumerable.Range(0, 32).OrderBy(_ => random.Next()))
        {
            string key = $"k{i:D2}";
            bool exists = i % 2 == 0;
            int original = random.Next(100);
            int value = random.Next(1, 100);
            int action = i % 3;
            source.Add(FormattableString.Invariant($"{{k:'{key}',v:{value},act:{action}}}"));
            if (exists)
            {
                foreach (string name in new[] { "items", "expected" })
                {
                    await session.ExecuteAsync(FormattableString.Invariant($"INSERT INTO {name} (KEY, VALUE) VALUES ('{key}', {{n:{original},g:'old'}})"), cancellationToken: CancellationToken.None);
                }
            }
            string? statement = (exists, action) switch
            {
                (true, 0) => FormattableString.Invariant($"UPDATE expected SET n = n + {value}, g = 'new' WHERE META().id = '{key}'"),
                (true, 1) => $"DELETE FROM expected WHERE META().id = '{key}'",
                (false, 2) => FormattableString.Invariant($"INSERT INTO expected (KEY, VALUE) VALUES ('{key}', {{n:{value},g:'new'}})"),
                _ => null
            };
            if (statement is not null)
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement + " RETURNING META().id AS id, n", cancellationToken: CancellationToken.None);
                expectedCount += result.AffectedCount;
                await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                { expectedRows.Add((row.GetString(0)!, (decimal)row.GetValue(1)!)); }
            }
        }
        string on = ansi ? "META(t).id = s.k" : "KEY s.k";
        string insert = ansi ? "(KEY s.k, VALUE {n:s.v,g:'new'})" : "{n:s.v,g:'new'}";
        string merge = "MERGE INTO items t USING [" + string.Join(",", source) + "] AS s ON " + on +
            " WHEN MATCHED THEN UPDATE SET t.n = t.n + s.v, t.g = 'new' WHERE s.act = 0" +
            " WHEN MATCHED THEN DELETE WHERE s.act = 1 WHEN NOT MATCHED THEN INSERT " + insert +
            " WHERE s.act = 2 AND t IS MISSING RETURNING META().id AS id, t.n";

        // Act
        await using var actual = (DatabaseResultSet)await session.ExecuteAsync(merge, cancellationToken: CancellationToken.None);
        var rows = new List<(string Id, decimal Value)>();
        await foreach (var row in actual.GetRowsAsync(CancellationToken.None))
        { rows.Add((row.GetString(0)!, (decimal)row.GetValue(1)!)); }

        // Assert: check complete contents plus each secondary index across old and new keys.
        actual.AffectedCount.ShouldBe(expectedCount);
        rows.ShouldBe(expectedRows);
        async Task<string[]> ContentsAsync(string name)
        {
            var contents = await DocumentSubqueryTests.RowsAsync(session, $"SELECT META(d).id, d FROM {name} d ORDER BY META(d).id");
            return contents.Select(row => row.GetString(0) + ":" + ((JsonElement)row.GetValue(1)!).GetRawText()).ToArray();
        }
        (await ContentsAsync("items")).ShouldBe(await ContentsAsync("expected"));
        var expectedContents = await DocumentSubqueryTests.RowsAsync(session, "SELECT META().id, n, g FROM expected");
        await database.RunAsync(session, async operation =>
        {
            var snapshot = operation.Context.Snapshot;
            var collection = database.Catalog.FindCollection("items", snapshot).ShouldNotBeNull();
            foreach (int number in Enumerable.Range(0, 200))
            {
                var actualEntries = await database.Catalog.SearchIndexAsync(collection.Id, "ix_n", (decimal)number, true, (decimal)number, true, snapshot, CancellationToken.None);
                actualEntries.Select(entry => entry.Id).Order(StringComparer.Ordinal).ShouldBe(
                    expectedContents.Where(row => (decimal)row.GetValue(1)! == number).Select(row => row.GetString(0)).Order(StringComparer.Ordinal));
            }
            foreach (string group in new[] { "old", "new" })
            {
                var actualEntries = await database.Catalog.SearchIndexAsync(collection.Id, "ix_group", group, true, group, true, snapshot, CancellationToken.None);
                actualEntries.Select(entry => entry.Id).Order(StringComparer.Ordinal).ShouldBe(
                    expectedContents.Where(row => row.GetString(2) == group).Select(row => row.GetString(0)).Order(StringComparer.Ordinal));
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: lookup and ANSI forms apply only the declared action branches")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ActionCombinations_ShouldReturnSelectedImages(bool ansi)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-combinations", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.CreateCollectionAsync("items", CancellationToken.None);
        for (int mask = 1; mask <= 7; mask++)
        {
            await session.ExecuteAsync("DELETE FROM items", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a',{n:1,stale:true}), ('b',{n:2})", cancellationToken: CancellationToken.None);
            bool update = (mask & 1) != 0, delete = (mask & 2) != 0, insert = (mask & 4) != 0;
            string query = "MERGE INTO items t USING ['a','b','c'] AS s ON " + (ansi ? "META(t).id = s" : "KEY s");
            if (update) { query += " WHEN MATCHED THEN UPDATE SET t.n = t.n + 10 UNSET t.stale" + (delete ? " WHERE s = 'a'" : ""); }
            if (delete) { query += " WHEN MATCHED THEN DELETE" + (update ? " WHERE s = 'b'" : ""); }
            if (insert) { query += " WHEN NOT MATCHED THEN INSERT " + (ansi ? "(KEY s, VALUE {n:3})" : "{n:3}"); }

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(query + " RETURNING META().id, n, stale", cancellationToken: CancellationToken.None);
            var values = new List<decimal>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                values.Add((decimal)row.GetValue(1)!);
                if (update && row.GetString(0) == "a") { row.IsMissing(2).ShouldBeTrue(); }
            }

            // Assert
            var expected = new List<decimal>();
            if (update || delete) { expected.Add(update ? 11 : 1); expected.Add(delete ? 2 : 12); }
            if (insert) { expected.Add(3); }
            values.ShouldBe(expected);
            result.AffectedCount.ShouldBe((long)expected.Count);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: blank, NULL, MISSING and numeric keys miss the target and retain INSERT key validation")]
    [InlineData(false, "''")]
    [InlineData(false, "' '")]
    [InlineData(true, "''")]
    [InlineData(true, "' '")]
    [InlineData(false, "NULL")]
    [InlineData(false, "s.absent")]
    [InlineData(false, "10")]
    [InlineData(true, "NULL")]
    [InlineData(true, "s.absent")]
    [InlineData(true, "10")]
    public async Task ExecuteAsync_InvalidKeys_ShouldMissAndFailOnlyAnInvalidInsert(bool ansi, string key)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-keys", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);
        string merge = "MERGE INTO items t USING [{}] AS s ON " + (ansi ? "META(t).id = " : "KEY ") + key;
        string insert = ansi ? "(KEY " + key + ", VALUE {})" : "{}";

        // Act / Assert
        (await session.ExecuteAsync(merge + " WHEN MATCHED THEN DELETE", cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(0);
        (await session.ExecuteAsync(merge + " WHEN NOT MATCHED THEN INSERT " + insert + " WHERE FALSE", cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(0);
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(merge + " WHEN NOT MATCHED THEN INSERT " + insert, cancellationToken: CancellationToken.None));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
        if (ansi)
        {
            (await session.ExecuteAsync(merge + " WHEN NOT MATCHED THEN INSERT (KEY 'actual', VALUE {n:1}) WHERE t IS MISSING AND META(t).id IS MISSING",
                cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(1);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: repeated mutations refuse before changing content or versions")]
    [InlineData("['a','a']", "WHEN MATCHED THEN UPDATE SET t.n = 9", "CD01046")]
    [InlineData("['a','a']", "WHEN MATCHED THEN DELETE", "CD01046")]
    [InlineData("['a']", "WHEN MATCHED THEN UPDATE SET t.n = 9 WHEN MATCHED THEN DELETE", "CD01046")]
    [InlineData("[{k:'a',n:1},{k:'a',n:2}]", "WHEN MATCHED THEN UPDATE SET t.n = 9 WHERE s.n = 1 WHEN MATCHED THEN DELETE WHERE s.n = 2", "CD01046")]
    [InlineData("['x','x']", "WHEN NOT MATCHED THEN INSERT {n:9}", "CD05023")]
    public async Task ExecuteAsync_RepeatedMutation_ShouldPreserveTargets(string source, string actions, string code)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-duplicates", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);
        string key = source.StartsWith("[{", StringComparison.Ordinal) ? "s.k" : "s";

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "MERGE INTO items t USING " + source + " AS s ON KEY " + key + " " + actions, cancellationToken: CancellationToken.None));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
        (await items.GetAsync(session, "x", CancellationToken.None)).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: a later lookup cannot see an earlier planned ANSI insert")]
    public async Task ExecuteAsync_LaterLookupOfPendingInsert_ShouldUseStatementSnapshot()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-pending-miss", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        int decisions = 0;
        var decidedAtWrite = new List<int>();
        database.ObserveMergePhase = phase =>
        {
            if (phase == DocumentMergePhase.Decision) { decisions++; }
            if (phase == DocumentMergePhase.Apply) { decidedAtWrite.Add(decisions); }
        };

        // Act
        var result = await session.ExecuteAsync("MERGE INTO items t USING [{k:'z',v:'x'},{k:'x',v:'y'}] AS s ON META(t).id = s.k" +
            " WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT (KEY s.v, VALUE {n:s.k})", cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(2);
        decidedAtWrite.ShouldBe(new[] { 2, 2 });
        Encoding.UTF8.GetString((await items.GetAsync(session, "x", CancellationToken.None)).ShouldNotBeNull().Content.Span).ShouldBe("{\"n\":\"z\"}");
        Encoding.UTF8.GetString((await items.GetAsync(session, "y", CancellationToken.None)).ShouldNotBeNull().Content.Span).ShouldBe("{\"n\":\"x\"}");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: empty sources skip actions and RETURNING preflight rolls back")]
    public async Task ExecuteAsync_EmptyOrInvalidReturning_ShouldPreserveTheTarget()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-preflight", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);
        using var deep = JsonDocument.Parse(new string('[', 256) + "0" + new string(']', 256), new JsonDocumentOptions { MaxDepth = 256 });

        // Act / Assert
        await using var empty = (DatabaseResultSet)await session.ExecuteAsync("MERGE INTO items t USING [] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.n = 1/0 RETURNING n", cancellationToken: CancellationToken.None);
        empty.AffectedCount.ShouldBe(0);
        int emptyRows = 0;
        await foreach (var _ in empty.GetRowsAsync(CancellationToken.None)) { emptyRows++; }
        emptyRows.ShouldBe(0);
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "MERGE INTO items t USING ['a'] AS s ON KEY s WHEN MATCHED THEN DELETE RETURNING $deep AS value",
            new Dictionary<string, object?> { ["deep"] = deep.RootElement }, CancellationToken.None));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05019");
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: ANSI INSERT cannot recreate a target deleted by the same statement")]
    [InlineData("['a','missing']")]
    [InlineData("['missing','a']")]
    public async Task ExecuteAsync_InsertOfDeletedTarget_ShouldKeepInsertDuplicateFailure(string source)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-existing-insert", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DocumentDuplicateKeyException>(async () => await session.ExecuteAsync(
            "MERGE INTO items t USING " + source + " AS s ON META(t).id = s WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT (KEY 'a', VALUE {})",
            cancellationToken: CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD03012");
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: filtered matched rows do not claim a duplicate target")]
    public async Task ExecuteAsync_FilteredRepeatedTarget_ShouldApplyOneAction()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-filtered", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await items.PutAsync(session, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);

        // Act
        var result = await session.ExecuteAsync("MERGE INTO items t USING [0,1,2] AS s ON KEY 'a' WHEN MATCHED THEN UPDATE SET t.n = 9 WHERE s = 1" +
            " WHEN MATCHED THEN DELETE WHERE s = 3", cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(1);
        session.LastQueryKeyLookups.ShouldBe(1);
        Encoding.UTF8.GetString((await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Content.Span).ShouldBe("{\"n\":9}");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: nested action and RETURNING reads see the statement snapshot and actual image versions")]
    public async Task ExecuteAsync_SelfSourceAndReturningSubquery_ShouldReadOnlyStatementStartContent()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-self", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await DocumentSubqueryTests.SeedAsync(session);
        var items = await session.GetCollectionAsync("items", CancellationToken.None);
        var deleted = (await items.GetAsync(session, "b", CancellationToken.None)).ShouldNotBeNull();

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session,
            "MERGE INTO items t USING items s ON KEY META(s).id WHEN MATCHED THEN UPDATE SET t.n = t.n + s.n WHERE s.n <> 2 " +
            "WHEN MATCHED THEN DELETE WHERE t.n = 2 RETURNING META().id AS id, META().version AS version, n, (SELECT RAW old.n FROM items old WHERE t.n > 0 ORDER BY old.n) AS previous");

        // Assert
        rows.Count.ShouldBe(3);
        foreach (var row in rows)
        {
            string id = row.GetString(0)!;
            var image = id == "b" ? deleted : (await items.GetAsync(session, new(id), CancellationToken.None)).ShouldNotBeNull();
            row.GetValue(1).ShouldBe((decimal)image.Version.Value);
            row.GetValue(2).ShouldBe(id == "c" ? 6m : 2m);
            ((JsonElement)row.GetValue(3)!).GetRawText().ShouldBe("[1,2,3]");
        }
        (await items.GetAsync(session, "b", CancellationToken.None)).ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: invalid SET and UNSET paths retain UPDATE diagnostics and restore content")]
    [InlineData("SET t.n[0] = 2", "CD02016")]
    [InlineData("UNSET t.n[0]", "CD02016")]
    [InlineData("SET t.n = 9 UNSET t.n", "CD01017")]
    public async Task ExecuteAsync_InvalidPatch_ShouldKeepUpdateDiagnostic(string patch, string code)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-patch", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "MERGE INTO items t USING ['x','a'] AS s ON KEY s WHEN MATCHED THEN UPDATE " + patch + " WHEN NOT MATCHED THEN INSERT {}",
            cancellationToken: CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
        (await items.GetAsync(session, "x", CancellationToken.None)).ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: DELETE RETURNING star preserves stored UTF-8 on fresh and cached targets")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_DeleteReturningStar_ShouldPreserveStoredBytes(bool primeCache)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-raw-image", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        byte[] content = " \r\n {\"na\\u006de\" : 1.00} \t\n"u8.ToArray();
        await items.PutAsync(session, "a", content, cancellationToken: CancellationToken.None);

        // Act
        string source = primeCache
            ? "(SELECT i AS i, META(d).id AS k FROM [0,1] AS i JOIN items d ON META(d).id = 'a') AS s"
            : "[{i:1,k:'a'}] AS s";
        var rows = await DocumentSubqueryTests.RowsAsync(session, "MERGE INTO items t USING " + source +
            " ON KEY s.k WHEN MATCHED THEN DELETE WHERE s.i = 1 RETURNING *");

        // Assert
        rows.ShouldHaveSingleItem().GetBytes(0).ToArray().ShouldBe(content);
        session.LastQueryKeyLookups.ShouldBe(primeCache ? 2L : 1L);
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: a keyspace source stages three actions and rejects a selected missing insert key")]
    public async Task ExecuteAsync_KeyspaceSource_ShouldApplyThreeActionsOnlyAfterValidation()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-keyspace-actions", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await DocumentSubqueryTests.SeedAsync(session);
        await session.ExecuteAsync("CREATE INDEX ix_n ON items (n)", cancellationToken: CancellationToken.None);
        await SeedActionSourcesAsync(session);
        const string merge = "MERGE INTO items t USING sources s ON KEY s.k " +
            "WHEN MATCHED THEN UPDATE SET t.n = t.n + s.v WHERE s.act = 'u' " +
            "WHEN MATCHED THEN DELETE WHERE s.act = 'd' WHEN NOT MATCHED THEN INSERT {n:s.v} WHERE s.act = 'i'";
        const string returning = " RETURNING META().id AS id, n";
        const string versions = "SELECT META().id, META().version FROM items ORDER BY META().id";
        var before = await DocumentSubqueryTests.RowsAsync(session, versions);

        // Act / Assert: the fifth source row selects INSERT without a key. Earlier decisions stay private.
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(merge + returning, cancellationToken: CancellationToken.None));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        var unchanged = await DocumentSubqueryTests.RowsAsync(session, versions);
        unchanged.Select(row => (row.GetString(0), row.GetValue(1))).ShouldBe(before.Select(row => (row.GetString(0), row.GetValue(1))));
        await AssertItemsAndIndexAsync(database, session, [("a", 1m), ("b", 2m), ("c", 3m)], [11m, 30m, 50m]);

        var rows = await ReturningAsync(session, merge + " AND s.k IS NOT MISSING" + returning, 3);
        Images(rows).ShouldBe(new[] { ("a", 11m), ("b", 2m), ("z", 30m) });
        await AssertItemsAndIndexAsync(database, session, [("a", 11m), ("c", 3m), ("z", 30m)], [1m, 2m, 40m, 50m]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: ANSI actions return images in descending derived-source order")]
    public async Task ExecuteAsync_OrderedDerivedSource_ShouldReturnImagesInSourceOrder()
    {
        // Arrange: start with the rows left by the lookup form.
        await using var engine = DocumentDatabaseEngine.Create("merge-ordered-source", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.CreateCollectionAsync("items", CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a',{n:11}),('c',{n:3}),('z',{n:30})", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX ix_n ON items (n)", cancellationToken: CancellationToken.None);
        await SeedActionSourcesAsync(session);

        // Act
        var rows = await ReturningAsync(session, "MERGE INTO items t USING " +
            "(SELECT x.k AS k, x.v AS v FROM sources x WHERE x.k IS NOT NULL ORDER BY x.v DESC) q ON META(t).id = q.k " +
            "WHEN MATCHED THEN UPDATE SET t.n = q.v WHEN NOT MATCHED THEN INSERT (KEY q.k, VALUE {n:q.v, fresh:true}) " +
            "RETURNING META(t).id AS id, t.n, t.fresh", 4);

        // Assert
        Images(rows).ShouldBe(new[] { ("c", 40m), ("z", 30m), ("b", 20m), ("a", 10m) });
        rows.Select(row => row.IsMissing(2)).ShouldBe(new[] { true, true, false, true });
        rows[2].GetBoolean(2).ShouldBeTrue();
        await AssertItemsAndIndexAsync(database, session, [("a", 10m), ("b", 20m), ("c", 40m), ("z", 30m)], [3m, 11m]);
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT RAW META().id FROM items WHERE fresh = TRUE"))
            .ShouldHaveSingleItem().GetString(0).ShouldBe("b");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: an aggregate over the target produces one insert from the statement snapshot")]
    public async Task ExecuteAsync_AggregateSourceOverTarget_ShouldInsertSnapshotTotal()
    {
        // Arrange: start with the four rows produced by the ordered ANSI form.
        await using var engine = DocumentDatabaseEngine.Create("merge-aggregate-source", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a',{n:10}),('b',{n:20,fresh:true}),('c',{n:40}),('z',{n:30})", cancellationToken: CancellationToken.None);

        // Act
        var result = await session.ExecuteAsync("MERGE INTO items t USING (SELECT SUM(i.n) AS total, COUNT(*) AS c FROM items i) q " +
            "ON KEY 'total' WHEN MATCHED THEN UPDATE SET t.n = q.total WHEN NOT MATCHED THEN INSERT {n:q.total, c:q.c}", cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(1);
        var total = (await items.GetAsync(session, "total", CancellationToken.None)).ShouldNotBeNull();
        using var json = JsonDocument.Parse(total.Content);
        json.RootElement.GetProperty("n").GetInt32().ShouldBe(100);
        json.RootElement.GetProperty("c").GetInt32().ShouldBe(4);
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT RAW COUNT(*) FROM items")).ShouldHaveSingleItem().GetValue(0).ShouldBe(5m);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: Halloween protection prevents a self-insert from copying its copies")]
    public async Task ExecuteAsync_SelfInsert_ShouldCopyOnlyTheFiftyOriginalRows()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-halloween-insert", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedNumberedItemsAsync(session, 50);

        // Act
        var result = await session.ExecuteAsync("MERGE INTO items t USING items s ON KEY META(s).id || '-c' " +
            "WHEN NOT MATCHED THEN INSERT {n:s.n + 1000}", cancellationToken: CancellationToken.None);

        // Assert: every original survives and exactly one copy with the derived value is present.
        result.AffectedCount.ShouldBe(50);
        var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT META().id, n FROM items");
        rows.Count.ShouldBe(100);
        var values = Images(rows).ToDictionary(image => image.Id, image => image.N, StringComparer.Ordinal);
        for (int index = 0; index < 50; index++)
        {
            string key = FormattableString.Invariant($"d{index:D2}");
            values[key].ShouldBe((decimal)index);
            values[key + "-c"].ShouldBe(1000m + index);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: Halloween protection moves each matching indexed value out of the source range once")]
    public async Task ExecuteAsync_SelfUpdateLeavingSourceRange_ShouldMoveEachPostingOnce()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-halloween-update", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedNumberedItemsAsync(session, 40);
        await session.ExecuteAsync("CREATE INDEX ix_n ON items (n)", cancellationToken: CancellationToken.None);

        // Act
        var result = await session.ExecuteAsync("MERGE INTO items t USING (SELECT META(x).id AS id FROM items x WHERE x.n < 100) s " +
            "ON KEY s.id WHEN MATCHED THEN UPDATE SET t.n = t.n + 100", cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(40);
        var bounds = (await DocumentSubqueryTests.RowsAsync(session, "SELECT MIN(n) AS lo, MAX(n) AS hi FROM items")).ShouldHaveSingleItem();
        bounds.GetValue(0).ShouldBe(100m);
        bounds.GetValue(1).ShouldBe(139m);
        var expected = Enumerable.Range(0, 40).Select(i => (FormattableString.Invariant($"d{i:D2}"), 100m + i)).ToArray();
        await AssertItemsAndIndexAsync(database, session, expected, []);
        (await ReadIndexAsync(database, session, 0, 99)).ShouldBeEmpty();
        (await ReadIndexAsync(database, session, 100, 139)).ShouldBe(expected.Select(item => item.Item1));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: a second MERGE sees prior transaction writes and rollback restores the original index")]
    public async Task ExecuteAsync_RepeatedMergeInTransaction_ShouldReadOwnWritesAndRollback()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-own-writes", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX ix_n ON items (n)", cancellationToken: CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('own',{n:2})", cancellationToken: CancellationToken.None);
        const string merge = "MERGE INTO items t USING ['a','own','fresh'] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.n = t.n + 100 " +
            "WHEN NOT MATCHED THEN INSERT {n:7} RETURNING META().id, n";

        // Act
        var first = await ReturningAsync(session, merge, 3);
        var second = await ReturningAsync(session, merge, 3);
        await transaction.RollbackAsync(CancellationToken.None);

        // Assert
        Images(first).ShouldBe(new[] { ("a", 101m), ("own", 102m), ("fresh", 7m) });
        Images(second).ShouldBe(new[] { ("a", 201m), ("own", 202m), ("fresh", 107m) });
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
        await AssertItemsAndIndexAsync(database, session, [("a", 1m)], [2m, 7m, 101m, 102m, 107m, 201m, 202m]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: an existing ANSI insert destination rolls back the preceding applied insert")]
    public async Task ExecuteAsync_UnmatchedExistingInsertDestination_ShouldUndoEarlierInsertAndPosting()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-ansi-write-duplicate", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX ix_n ON items (n)", cancellationToken: CancellationToken.None);
        int attempted = 0;
        database.ObserveMergePhase = phase => { if (phase == DocumentMergePhase.Apply) { attempted++; } };

        // Act
        var error = await Should.ThrowAsync<DocumentDuplicateKeyException>(async () => await session.ExecuteAsync(
            "MERGE INTO items t USING ['x','y'] AS s ON META(t).id = s WHEN NOT MATCHED THEN INSERT " +
            "(KEY CASE WHEN s = 'x' THEN 'new' ELSE 'a' END, VALUE {n:5})", cancellationToken: CancellationToken.None));

        // Assert: reaching the second write requires the first insert to have returned successfully.
        attempted.ShouldBe(2);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD03012");
        (await items.GetAsync(session, "new", CancellationToken.None)).ShouldBeNull();
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
        await AssertItemsAndIndexAsync(database, session, [("a", 1m)], [5m]);
    }

    private static async Task SeedActionSourcesAsync(DocumentDatabaseSession session)
    {
        await session.CreateCollectionAsync("sources", CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO sources (KEY, VALUE) VALUES ('1',{k:'a',v:10,act:'u'}),('2',{k:'b',v:20,act:'d'})," +
            "('3',{k:'z',v:30,act:'i'}),('4',{k:'c',v:40,act:'none'}),('5',{v:50,act:'i'}),('6',{k:null,v:60,act:'none'})", cancellationToken: CancellationToken.None);
    }

    private static async Task SeedNumberedItemsAsync(DocumentDatabaseSession session, int count)
    {
        await session.CreateCollectionAsync("items", CancellationToken.None);
        var values = Enumerable.Range(0, count).Select(i => FormattableString.Invariant($"('d{i:D2}', {{n:{i}}})"));
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES " + string.Join(',', values), cancellationToken: CancellationToken.None);
    }

    private static async Task<List<DatabaseRow>> ReturningAsync(DocumentDatabaseSession session, string merge, long affected)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(merge, cancellationToken: CancellationToken.None);
        result.AffectedCount.ShouldBe(affected);
        var rows = new List<DatabaseRow>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row); }
        return rows;
    }

    private static IEnumerable<(string Id, decimal N)> Images(IEnumerable<DatabaseRow> rows)
        => rows.Select(row => (row.GetString(0)!, (decimal)row.GetValue(1)!));

    private static async Task AssertItemsAndIndexAsync(DocumentDatabase database, DocumentDatabaseSession session,
        (string Id, decimal N)[] expected, decimal[] absentValues)
    {
        var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT META().id, n FROM items ORDER BY META().id");
        Images(rows).ShouldBe(expected);
        foreach (var group in expected.GroupBy(image => image.N))
        { (await ReadIndexAsync(database, session, group.Key, group.Key)).ShouldBe(group.Select(image => image.Id)); }
        foreach (decimal absent in absentValues)
        { (await ReadIndexAsync(database, session, absent, absent)).ShouldBeEmpty(); }
    }

    private static Task<string[]> ReadIndexAsync(DocumentDatabase database, DocumentDatabaseSession session, decimal lower, decimal upper)
        => database.RunAsync(session, async operation =>
        {
            var snapshot = operation.Context.Snapshot;
            var collection = database.Catalog.FindCollection("items", snapshot).ShouldNotBeNull();
            var entries = await database.Catalog.SearchIndexAsync(collection.Id, "ix_n", lower, true, upper, true, snapshot, CancellationToken.None);
            return entries.Select(entry => entry.Id).ToArray();
        }, CancellationToken.None).AsTask();
}
