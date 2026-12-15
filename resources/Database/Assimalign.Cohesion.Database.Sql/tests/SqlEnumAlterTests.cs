using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlEnumTests;
using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlEnumAlterTests
{
    private const string declaration = "CREATE TYPE mood AS ENUM ('zulu','blue','red')";
    private const string labels = "SELECT label,position FROM cohesion_schema.enum_labels WHERE type_name='mood' ORDER BY position";
    private const string rename = "ALTER TYPE mood RENAME VALUE 'blue' TO 'sky'";

    [Theory(DisplayName = "Cohesion Test [Sql] - RENAME names each dependent storing the old literal before and after reopen")]
    [InlineData("CREATE TABLE events(v mood DEFAULT 'blue')", "events.v")]
    [InlineData("CREATE TABLE events(v mood, CONSTRAINT valid CHECK (v <> 'blue'))", "valid")]
    [InlineData("CREATE TABLE events(id INT, g mood GENERATED ALWAYS AS ('blue'::mood) STORED)", "events.g")]
    [InlineData("CREATE TABLE events(v mood);CREATE INDEX subset ON events(v) WHERE v <> 'blue'", "subset")]
    [InlineData("CREATE TABLE events(v mood);CREATE INDEX subset ON events(v) WHERE v::text = 'sky'", "subset")]
    [InlineData("CREATE TABLE events(v mood, g TEXT GENERATED ALWAYS AS (v::text) STORED)", "events.g")]
    [InlineData("CREATE TABLE events(v mood);CREATE VIEW visible AS SELECT v FROM events WHERE v = 'blue'", "visible")]
    [InlineData("CREATE VIEW visible AS SELECT 'blue'::mood AS v", "visible")]
    [InlineData("CREATE TABLE events(v mood);CREATE VIEW base_view AS SELECT v FROM events;CREATE VIEW visible AS SELECT v FROM base_view WHERE v='blue'", "visible")]
    [InlineData("CREATE FUNCTION choose() RETURNS mood IMMUTABLE RETURN 'blue'::mood", "choose")]
    [InlineData("CREATE FUNCTION choose(v mood) RETURNS BOOL RETURN v = 'blue'", "choose")]
    [InlineData("CREATE DOMAIN calm AS mood CHECK (VALUE <> 'blue')", "calm")]
    [InlineData("CREATE DOMAIN calm AS mood DEFAULT 'blue'", "calm")]
    [InlineData("CREATE DOMAIN calm AS mood;CREATE TABLE events(v calm DEFAULT 'blue')", "events.v")]
    [InlineData("CREATE TABLE events(id INT);INSERT INTO events VALUES(1);ALTER TABLE events ADD COLUMN v mood DEFAULT 'blue';ALTER TABLE events ALTER COLUMN v DROP DEFAULT", "events.v")]
    [InlineData("CREATE FUNCTION choose(v mood) RETURNS mood IMMUTABLE RETURN v;CREATE VIEW visible AS SELECT choose('blue') AS v", "visible")]
    public async Task Rename_StoredLiteral_ShouldNameDependent(string sql, string dependent)
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, declaration);
            foreach (string statement in sql.Split(';')) { await ExecuteAsync(session, statement); }
            await VerifyAsync(database, session);
        }
        await using var reopened = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage.CaptureDurableImages() });
        var db = await reopened.OpenDatabaseAsync("db");
        await using var reader = await db.CreateSessionAsync();
        await VerifyAsync(db, reader);

        async Task VerifyAsync(SqlDatabase database, SqlDatabaseSession session)
        {
            var generation = database.Catalog.DdlGeneration;
            var error = await RefusesAsync(session, rename, "CS03302");
            error.Message.ShouldContain(dependent);
            database.Catalog.DdlGeneration.ShouldBe(generation);
            (await RowsAsync(session, "SELECT 'blue'::mood")).Single()[0].ShouldBe("blue");
            await RefusesAsync(session, "SELECT 'sky'::mood", "CS02022");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum edits preserve identity, dependent columns and unrelated text across reopen")]
    public async Task Alter_IndexedEnum_ShouldKeepRowsKeysAndOwners()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            await ExecuteAsync(session, declaration);
            await ExecuteAsync(session, "CREATE TYPE color AS ENUM ('blue')");
            await ExecuteAsync(session, "CREATE DOMAIN allowed AS mood CHECK (VALUE <> 'red')");
            await ExecuteAsync(session, "CREATE FUNCTION echo(v mood) RETURNS mood IMMUTABLE RETURN v");
            await ExecuteAsync(session, "CREATE TABLE events(v allowed, c color DEFAULT 'blue', txt TEXT DEFAULT 'blue', g mood GENERATED ALWAYS AS (v) STORED)");
            await ExecuteAsync(session, "CREATE INDEX event_order ON events(v)");
            await ExecuteAsync(session, "CREATE VIEW visible AS SELECT echo(v) AS v,g FROM events WHERE v <> 'red'");
            await ExecuteAsync(session, "INSERT INTO events(v) VALUES('blue'),('zulu')");
            var snapshot = db.Catalog.CaptureSnapshot();
            var before = snapshot.Domains.Single(d => d.Name == "mood").Enum!;
            long writes = storage.PageWrites("db", catalog: false);
            await ExecuteAsync(session, "ALTER TYPE mood ADD VALUE 'quiet' BEFORE 'blue'");
            await ExecuteAsync(session, "ALTER TYPE mood ADD VALUE 'warm' AFTER 'blue'");
            await ExecuteAsync(session, rename);
            storage.PageWrites("db", catalog: false).ShouldBe(writes);
            var current = db.Catalog.Domains.Single(d => d.Name == "mood").Enum!;
            current.Labels.Select(label => label.Text).ShouldBe(["zulu", "quiet", "sky", "warm", "red"]);
            current.Convert("quiet").Label.Id.ShouldBe(4);
            current.Convert("warm").Label.Id.ShouldBe(5);
            foreach (var label in before.Labels)
            {
                var replacement = current.Convert(label.Text == "blue" ? "sky" : label.Text).Label;
                replacement.Id.ShouldBe(label.Id);
                replacement.Key.ToArray().ShouldBe(label.Key.ToArray());
            }
            snapshot.Tables.Single().FindColumn("v")!.Enum.ShouldBeSameAs(before);
            before.Labels[1].Text.ShouldBe("blue");
            var generation = db.Catalog.DdlGeneration;
            await ExecuteAsync(session, "ALTER TYPE mood ADD VALUE IF NOT EXISTS 'sky' AFTER 'missing'");
            db.Catalog.DdlGeneration.ShouldBe(generation);
            session.LastStatementMetrics!.SelfCommits.ShouldBe(0);
            await ExecuteAsync(session, "INSERT INTO events(v) VALUES('warm'),('quiet')");
            await VerifyAsync(session);
        }
        await using var reopened = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage.CaptureDurableImages() });
        var database = await reopened.OpenDatabaseAsync("db");
        await using var reader = await database.CreateSessionAsync();
        await VerifyAsync(reader);

        static async Task VerifyAsync(SqlDatabaseSession session)
        {
            (await RowsAsync(session, "SELECT v,g FROM visible ORDER BY v")).ShouldBe(
                [["zulu", "zulu"], ["quiet", "quiet"], ["sky", "sky"], ["warm", "warm"]]);
            (await RowsAsync(session, "SELECT DISTINCT c,txt FROM events")).Single().ShouldBe(["blue", "blue"]);
            await RefusesAsync(session, "SELECT 'blue'::mood", "CS02022");
            await RefusesAsync(session, "INSERT INTO events(v) VALUES('red')", "CS03038");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Escaped labels match complete literal tokens and a dropped dependent releases the name")]
    public async Task Rename_QuotedLabel_ShouldDistinguishOtherLiterals()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TYPE mood AS ENUM ('a''b','A''B','x')");
        await ExecuteAsync(session, "CREATE TABLE items(v mood CHECK (v <> 'A''B'))");
        await ExecuteAsync(session, "INSERT INTO items VALUES('a''b')");
        await ExecuteAsync(session, "CREATE VIEW quoted AS SELECT v FROM items WHERE v='a''b'");
        const string sql = "ALTER TYPE mood RENAME VALUE 'a''b' TO ''";
        (await RefusesAsync(session, sql, "CS03302")).Message.ShouldContain("quoted");
        await ExecuteAsync(session, "DROP VIEW quoted");
        await ExecuteAsync(session, sql);
        (await RowsAsync(session, "SELECT v FROM items")).Single()[0].ShouldBe("");
        await ExecuteAsync(session, "ALTER TYPE mood ADD VALUE 'a''b' AFTER 'x'");
        (await RowsAsync(session, "SELECT v < 'a''b' FROM items")).Single()[0].ShouldBe(true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Two sessions refresh plans and parsed requests while an open reader keeps its result")]
    public async Task Execute_WarmPlanAndCursor_ShouldSeeConsistentLabels()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var writer = await db.CreateSessionAsync();
        await using var reader = await db.CreateSessionAsync();
        await ExecuteAsync(writer, declaration);
        await ExecuteAsync(writer, "CREATE TABLE events(v mood PRIMARY KEY)");
        await ExecuteAsync(writer, "INSERT INTO events VALUES('blue'),('zulu'),('red')");
        var hits = new List<bool>();
        db.PlanCache.Planned = (_, hit) => hits.Add(hit);
        const string ends = "SELECT enum_first(NULL::mood),enum_last(NULL::mood)";
        const string old = "SELECT 'blue'::mood";
        const string read = "SELECT v FROM events ORDER BY v";
        var prepared = SqlQueryRequest.FromSql(read);
        await using (var initial = (DatabaseResultSet)await reader.ExecuteAsync(prepared, CancellationToken.None))
        {
            var before = new List<string>();
            await foreach (var row in initial.GetRowsAsync()) { before.Add(row.GetString(0)!); }
            before.ShouldBe(["zulu", "blue", "red"]);
        }
        var cast = SqlQueryRequest.FromSql(old);
        (await RowsAsync(reader, ends)).Single().ShouldBe(["zulu", "red"]);
        hits.Clear();
        (await RowsAsync(reader, old)).Single()[0].ShouldBe("blue");
        (await RowsAsync(reader, old)).Single()[0].ShouldBe("blue");
        hits.ShouldBe([false, true]);
        await using (var parsed = (DatabaseResultSet)await reader.ExecuteAsync(cast, CancellationToken.None))
        {
            await using var rows = parsed.GetRowsAsync().GetAsyncEnumerator();
            (await rows.MoveNextAsync()).ShouldBeTrue();
            rows.Current.GetString(0).ShouldBe("blue");
        }
        await using var result = (DatabaseResultSet)await ExecuteAsync(reader, read);
        await using var cursor = result.GetRowsAsync().GetAsyncEnumerator();
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.Current.GetString(0).ShouldBe("zulu");

        await ExecuteAsync(writer, "ALTER TYPE mood ADD VALUE 'early' BEFORE 'zulu'");
        await ExecuteAsync(writer, "INSERT INTO events VALUES('early')");
        (await RowsAsync(writer, ends)).Single().ShouldBe(["early", "red"]);
        hits.Clear();
        await RowsAsync(writer, old);
        await RowsAsync(writer, old);
        hits.ShouldBe([false, true]);
        await ExecuteAsync(writer, rename);
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.Current.GetString(0).ShouldBe("blue");
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.Current.GetString(0).ShouldBe("red");
        (await cursor.MoveNextAsync()).ShouldBeFalse();

        foreach (var session in new[] { reader, writer })
        {
            await RefusesAsync(session, old, "CS02022");
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(cast, CancellationToken.None));
            failure.Diagnostics.Single().Code.ShouldBe("CS02022");
            (await RowsAsync(session, "SELECT 'early'::mood < 'zulu', 'sky'::mood < 'red'")).Single().ShouldBe([true, true]);
            (await RowsAsync(session, ends)).Single().ShouldBe(["early", "red"]);
            await using var fresh = (DatabaseResultSet)await session.ExecuteAsync(prepared, CancellationToken.None);
            var values = new List<string>();
            await foreach (var row in fresh.GetRowsAsync()) { values.Add(row.GetString(0)!); }
            values.ShouldBe(["early", "zulu", "sky", "red"]);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A statement interrupted before planning keeps the table, literal and labels in agreement")]
    [InlineData("SELECT v,'blue'::mood FROM events WHERE v='blue'", 0)]
    [InlineData("SELECT v,'blue'::mood FROM events CROSS JOIN cohesion_schema.enum_labels e WHERE v='blue' AND e.label='blue'", 1)]
    public async Task Execute_ConcurrentRename_ShouldKeepCapturedTableAndLiteralTogether(string sql, int captures)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var writer = await db.CreateSessionAsync();
        await using var reader = await db.CreateSessionAsync();
        await ExecuteAsync(writer, declaration);
        await ExecuteAsync(writer, "CREATE TABLE events(v mood)");
        await ExecuteAsync(writer, "INSERT INTO events VALUES('blue')");
        (await RowsAsync(reader, sql)).Single().ShouldBe(["blue", "blue"]);
        reader.LastStatementMetrics!.CatalogSnapshotCaptures.ShouldBe(captures);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var release = new ManualResetEventSlim();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlQueryExecutor.BeforePlan = _ => { captured.SetResult(); release.Wait(timeout.Token); };
        var reading = Task.Run(() => RowsAsync(reader, sql), timeout.Token);
        try
        {
            await captured.Task.WaitAsync(timeout.Token);
            SqlQueryExecutor.BeforePlan = null;
            await ExecuteAsync(writer, rename);
        }
        finally { SqlQueryExecutor.BeforePlan = null; release.Set(); }
        (await reading).Single().ShouldBe(["blue", "blue"]);
        await RefusesAsync(reader, sql, "CS02022");
        (await RowsAsync(reader, "SELECT v,'sky'::mood FROM events WHERE v='sky'")).Single().ShouldBe(["sky", "sky"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Every catalog write recovers one complete enum and its unchanged index")]
    [InlineData("ADD VALUE 'sky' BEFORE 'blue'")]
    [InlineData("ADD VALUE 'sky' AFTER 'blue'")]
    [InlineData("RENAME VALUE 'blue' TO 'sky'")]
    public async Task Restart_AlterEnumCrashPoints_ShouldKeepIndexOrder(string action)
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, declaration);
        await ExecuteAsync(session, "CREATE TABLE events(v mood)");
        await ExecuteAsync(session, "INSERT INTO events VALUES('red'),('blue'),('zulu')");
        await ExecuteAsync(session, "CREATE UNIQUE INDEX ix ON events(v)");
        var original = database.Catalog.Domains.Single().Enum!;
        var index = database.Catalog.GetIndexes(database.Catalog.Tables.Single().ObjectId).Single();
        long writes = storage.PageWrites("db", catalog: false);
        using var points = storage.RecordCrashPoints();
        await ExecuteAsync(session, "ALTER TYPE mood " + action);
        points.Dispose();
        session.LastStatementMetrics!.SelfCommits.ShouldBe(1);
        storage.PageWrites("db", catalog: false).ShouldBe(writes);
        database.Catalog.GetIndexes(database.Catalog.Tables.Single().ObjectId).Single().ShouldBeSameAs(index);
        var updated = database.Catalog.Domains.Single().Enum!;
        await VerifyAsync(session, updated, true);
        bool seenOld = false, seenNew = false;
        for (int i = 0; i < points.Count; i++)
        {
            await using var reopened = SqlDatabaseEngine.Create("recovered", new() { StorageStrategy = points.Open(i) });
            var db = await reopened.OpenDatabaseAsync("db");
            await using var reader = await db.CreateSessionAsync();
            var definition = db.Catalog.Domains.Single().Enum!;
            bool changed = definition.Find("sky") is not null;
            seenOld |= !changed;
            seenNew |= changed;
            var expected = changed ? updated : original;
            definition.Labels.Select(label => (label.Text, label.Id, Convert.ToHexString(label.Key.Span)))
                .ShouldBe(expected.Labels.Select(label => (label.Text, label.Id, Convert.ToHexString(label.Key.Span))));
            await VerifyAsync(reader, expected, changed);
        }
        seenOld.ShouldBeTrue();
        seenNew.ShouldBeTrue();

        async Task VerifyAsync(SqlDatabaseSession reader, SqlEnumDefinition expected, bool changed)
        {
            var rows = await RowsAsync(reader, labels);
            rows.ShouldBe(expected.Labels.Select((label, i) => new object?[] { label.Text, i + 1L }).ToArray());
            bool added = changed && action.StartsWith("ADD", StringComparison.Ordinal);
            var stored = expected.Labels.Where(label => !added || label.Text != "sky").Select(label => label.Text);
            (await RowsAsync(reader, "SELECT v FROM events ORDER BY CASE WHEN 1=1 THEN v ELSE v END")).Select(row => row[0]).ShouldBe(stored);
            reader.LastStatementMetrics!.PeakOrderedRows.ShouldBeGreaterThan(0);
            if (added) { await ExecuteAsync(reader, "INSERT INTO events VALUES('sky')"); }
            var sorted = await RowsAsync(reader, "SELECT v FROM events ORDER BY CASE WHEN 1=1 THEN v ELSE v END");
            var ordered = await RowsAsync(reader, "SELECT v FROM events WHERE v >= 'zulu' ORDER BY v");
            reader.LastStatementMetrics!.AccessPath.ShouldBe("ordered:ix:forward");
            reader.LastStatementMetrics.PeakOrderedRows.ShouldBe(0);
            ordered.ShouldBe(sorted);
            ordered.Select(row => row[0]).ShouldBe(expected.Labels.Select(label => label.Text));
            if (changed && !added) { await RefusesAsync(reader, "SELECT 'blue'::mood", "CS02022"); }
            if (!changed) { await RefusesAsync(reader, "SELECT 'sky'::mood", "CS02022"); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum endpoints retain their type and follow changes in a stored view")]
    public async Task Query_EnumEndpoints_ShouldUseCurrentDefinition()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, declaration);
        await ExecuteAsync(session, "CREATE VIEW endpoints AS SELECT enum_first(NULL::mood) AS lo, enum_last(NULL::mood) AS hi");
        const string sql = "SELECT lo,hi,lo < hi FROM endpoints";
        (await RowsAsync(session, sql)).Single().ShouldBe(["zulu", "red", true]);
        await ExecuteAsync(session, "ALTER TYPE mood ADD VALUE 'early' BEFORE 'zulu'");
        await ExecuteAsync(session, "ALTER TYPE mood RENAME VALUE 'red' TO 'late'");
        (await RowsAsync(session, sql)).Single().ShouldBe(["early", "late", true]);
        await ExecuteAsync(session, "CREATE TABLE entries(v mood)");
        await ExecuteAsync(session, "INSERT INTO entries VALUES(NULL),('late')");
        (await RowsAsync(session, "SELECT DISTINCT enum_first(v),enum_last(v) FROM entries")).Single().ShouldBe(["early", "late"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A full enum record refuses growth without losing the last durable addition")]
    public async Task Alter_FullRecord_ShouldKeepPreviousDefinition()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        int count = 0;
        await using (var engine = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            await ExecuteAsync(session, declaration);
            ulong generation = db.Catalog.DdlGeneration;
            for (; count < 254; count++)
            {
                try { await ExecuteAsync(session, $"ALTER TYPE mood ADD VALUE '{count}' AFTER 'blue'"); }
                catch (SqlCatalogException failure)
                {
                    failure.Diagnostics.Single().Code.ShouldBe("CS05042");
                    break;
                }
            }
            count.ShouldBeInRange(41, 253);
            db.Catalog.DdlGeneration.ShouldBe(generation + (ulong)count);
            db.Catalog.Domains.Single().Enum!.Labels.Count.ShouldBe(count + 3);
        }

        await using var reopened = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage.CaptureDurableImages() });
        var database = await reopened.OpenDatabaseAsync("db");
        await using var reader = await database.CreateSessionAsync();
        var order = await RowsAsync(reader, labels);
        order.Count.ShouldBe(count + 3);
        order[2][0].ShouldBe((count - 1).ToString(CultureInfo.InvariantCulture));
        await RefusesAsync(reader, $"SELECT '{count}'::mood", "CS02022");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The 255th insertion after the first of two labels exhausts the 32-byte gap")]
    public async Task Alter_ExhaustedKey_ShouldRefuseWithoutPublication()
    {
        // The complete history exceeds one page. Keep the adjacent pair at
        // insertion 246 to exercise the same final eight splits through SQL.
        var definition = SqlEnumDefinition.Create("mood", ["left", "right"]);
        for (int i = 1; i <= 246; i++)
        {
            definition = definition.Add(i.ToString(CultureInfo.InvariantCulture), false, "left", true);
        }
        var pair = new SqlEnumDefinition("mood", [definition.Labels[0], definition.Labels[1]]);
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var seed = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage }))
        {
            var db = await seed.CreateDatabaseAsync("db");
            await db.Catalog.CreateDomainAsync(new SqlCatalogDomain("mood", "ENUM", null, false, null, null, [],
                DatabaseObjectOwner.Adhoc, null) { Enum = pair });
        }
        var working = storage.CaptureDurableImages();
        await using var engine = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = working });
        var database = await engine.OpenDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        for (int i = 247; i <= 254; i++)
        {
            definition = definition.Add(i.ToString(CultureInfo.InvariantCulture), false, "left", true);
            await ExecuteAsync(session, $"ALTER TYPE mood ADD VALUE '{i}' AFTER 'left'");
        }
        var gap = database.Catalog.Domains.Single().Enum!;
        gap.Labels[1].Key.Length.ShouldBe(32);
        gap.Labels[1].Key.ToArray().ShouldBe(definition.Labels[1].Key.ToArray());
        var generation = database.Catalog.DdlGeneration;
        await RefusesAsync(session, "ALTER TYPE mood ADD VALUE '255' AFTER 'left'", "CS02111");
        database.Catalog.DdlGeneration.ShouldBe(generation);
        database.Catalog.Domains.Single().Enum.ShouldBeSameAs(gap);
        var expected = gap.Labels.Select(label => label.Text).ToArray();
        (await RowsAsync(session, labels)).Select(row => row[0]).ShouldBe(expected);

        await using var restored = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = working.CaptureDurableImages() });
        var reopened = await restored.OpenDatabaseAsync("db");
        await using var reader = await reopened.CreateSessionAsync();
        (await RowsAsync(reader, labels)).Select(row => row[0]).ShouldBe(expected);
        await RefusesAsync(reader, "ALTER TYPE mood ADD VALUE '255' AFTER 'left'", "CS02111");
    }
}
