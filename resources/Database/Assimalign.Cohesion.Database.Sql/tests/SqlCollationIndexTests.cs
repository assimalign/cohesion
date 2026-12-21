using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>Exercises collation agreement across index writes, seeks, constraints and restart.</summary>
public sealed class SqlCollationIndexTests
{
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: folded seeks and ranges preserve original row text")]
    public async Task Seek_FoldedColumns_ShouldAgreeWithScanAndExpressionOverrides()
    {
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("collation-seeks", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t (id INT, name TEXT COLLATE case_accent_insensitive)");
        await Execute(session, "INSERT INTO t VALUES (1, 'Álice'), (2, 'alice'), (3, 'Bob'), (4, 'charlie')");
        string[] predicates = ["name = 'ALICE'", "name >= 'ALICE' AND name < 'CHARLIE'", "name BETWEEN 'alice' AND 'BOB'", "name COLLATE case_accent_insensitive = 'alice'"];
        var expected = new List<string[]>();
        foreach (string predicate in predicates)
        {
            expected.Add(await Names(session, $"SELECT name FROM t WHERE {predicate} ORDER BY id"));
        }
        await Execute(session, "CREATE INDEX ix_name ON t(name)");
        for (int i = 0; i < predicates.Length; i++)
        {
            (await Names(session, $"SELECT name FROM t WHERE {predicates[i]} ORDER BY id")).ShouldBe(expected[i]);
            Metrics(session).AccessPath.ShouldBe("seek:ix_name");
        }
        expected[0].ShouldBe(new[] { "Álice", "alice" });
        (await Names(session, "SELECT name FROM t WHERE name = 'alice' COLLATE binary")).ShouldBe(new[] { "alice" });
        Metrics(session).AccessPath.ShouldBe("scan");
        (await Names(session, "SELECT name FROM t WHERE name COLLATE binary = 'alice'")).ShouldBe(new[] { "alice" });
        Metrics(session).AccessPath.ShouldBe("scan");
        await Execute(session, "CREATE TABLE exact (name TEXT COLLATE binary)");
        await Execute(session, "INSERT INTO exact VALUES ('Alice'), ('alice')");
        await Execute(session, "CREATE INDEX ix_exact ON exact(name)");
        (await Should.ThrowAsync<DatabaseException>(() => Names(session,
            "SELECT name FROM exact WHERE 'alice' COLLATE case_insensitive = name COLLATE binary ORDER BY name")))
            .Diagnostics[0].Code.ShouldBe("CS02100");
        (await Should.ThrowAsync<DatabaseException>(() => Names(session,
            "SELECT name FROM exact WHERE 'alice' COLLATE binary = name COLLATE case_insensitive")))
            .Diagnostics[0].Code.ShouldBe("CS02100");
        (await Names(session, "SELECT name FROM exact WHERE 'alice' COLLATE case_insensitive = name ORDER BY name"))
            .ShouldBe(new[] { "Alice", "alice" });
        Metrics(session).AccessPath.ShouldBe("ordered:ix_exact:forward");
        Metrics(session).PeakOrderedRows.ShouldBe(0);
        (await Names(session, "SELECT name FROM exact WHERE 'alice' COLLATE binary = name COLLATE binary"))
            .ShouldBe(new[] { "alice" });
        Metrics(session).AccessPath.ShouldBe("seek:ix_exact");

        foreach (var collation in new[] { Collation.Binary, Collation.CaseInsensitive, Collation.CaseAccentInsensitive })
        {
            await CheckSplitKeysAsync(database, session, collation);
        }
    }

    private static async Task CheckSplitKeysAsync(SqlDatabase database, SqlDatabaseSession session, Collation collation)
    {
        // Adjacent CJK scalars differ before their final UTF-8 byte. The common
        // suffix forces leaf splits whose shortest separators end inside a scalar.
        string table = $"words{collation.Id}";
        string index = $"ix{collation.Id}";
        string suffix = new string('界', 180) + "\0É😀";
        string[] words = ["", "\0", "A\u0301", "\uFFFD", "😀",
            .. Enumerable.Range(0, 48).Select(i => (char)(0x4E00 + 64 * i) + suffix)];
        await Execute(session, $"CREATE TABLE {table} (name TEXT COLLATE {collation.Name}, id INT)");
        for (int i = 0; i < words.Length; i++)
        {
            await session.ExecuteAsync($"INSERT INTO {table} VALUES (@name, @id)",
                new Dictionary<string, object?> { ["name"] = words[i], ["id"] = i }, CancellationToken.None);
        }
        string query = $"SELECT name FROM {table} ORDER BY name";
        var expected = await Names(session, query);
        expected.ShouldBe(words.OrderBy(word => word, Comparer<string>.Create(collation.Compare)).ToArray());
        await Execute(session, $"CREATE INDEX {index} ON {table}(name)");
        var registration = database.IndexManager.ExportRegistrations().Single(item => item.Definition.Name == index);
        using (var page = database.DataStorage.PageManager.GetPage((PageId)registration.RootPageId))
        {
            // Format 3. The root's first separator contains a tag and collation,
            // followed by only the first one or two bytes of a three-byte scalar.
            var body = page.Page.AsBodySpan();
            body[3].ShouldNotBe((byte)1);
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(body[32..]);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]) & 0x3FFF;
            var separator = body.Slice(offset + 2, length);
            separator[0].ShouldBe((byte)DatabaseType.String);
            separator[1].ShouldBe(collation.Id);
            System.Text.Unicode.Utf8.IsValid(separator[2..]).ShouldBeFalse();
        }

        (await Names(session, query)).ShouldBe(expected);
        (await Names(session, query + " DESC")).ShouldBe(expected.Reverse().ToArray());
        (await Names(session, $"SELECT name FROM {table} WHERE name >= '一' AND name < '怀' ORDER BY id"))
            .ShouldBe(words[5..]);
        string range = $"SELECT name FROM {table} WHERE name >= '一' AND name < '怀' ORDER BY name";
        (await Names(session, range + " LIMIT 4")).ShouldBe(words[5..9]);
        Metrics(session).AccessPath.ShouldBe($"ordered:{index}:forward");
        (await Names(session, range + " DESC LIMIT 4")).ShouldBe(words[^4..].Reverse().ToArray());
        Metrics(session).AccessPath.ShouldBe($"ordered:{index}:backward");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: UNIQUE index rejects folded duplicates on insert and update")]
    public async Task Unique_FoldedKeys_ShouldRejectInsertUpdateAndBackfillDuplicates()
    {
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("collation-unique", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t (id INT, name TEXT COLLATE case_insensitive UNIQUE)");
        await Execute(session, "INSERT INTO t VALUES (1, 'Alice'), (2, 'Bob')");
        await SqlConstraintAssertions.ThrowAsync(() => Execute(session, "INSERT INTO t VALUES (3, 'alice')"));
        await SqlConstraintAssertions.ThrowAsync(() => Execute(session, "UPDATE t SET name = 'ALICE' WHERE id = 2"));
        (await Names(session, "SELECT name FROM t ORDER BY id")).ShouldBe(new[] { "Alice", "Bob" });
        await Execute(session, "UPDATE t SET name = 'ALICE' WHERE id = 1");
        (await Names(session, "SELECT name FROM t WHERE name = 'alice'")).ShouldBe(new[] { "ALICE" });
        await Execute(session, "CREATE TABLE duplicates (name TEXT COLLATE case_insensitive)");
        await Execute(session, "INSERT INTO duplicates VALUES ('Alice'), ('alice')");
        await SqlConstraintAssertions.ThrowAsync(() => Execute(session, "CREATE UNIQUE INDEX ux ON duplicates(name)"));
        await SqlConstraintAssertions.ThrowAsync(() => Execute(session, "ALTER TABLE duplicates ADD CONSTRAINT uq UNIQUE(name)"));
        await Execute(session, "CREATE TABLE composite (tenant INT, name TEXT COLLATE case_insensitive, UNIQUE(tenant, name))");
        await Execute(session, "INSERT INTO composite VALUES (1, 'Alice'), (2, 'alice')");
        await SqlConstraintAssertions.ThrowAsync(() => Execute(session, "INSERT INTO composite VALUES (1, 'ALICE')"));
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: default and column overrides survive restart with enforcing indexes")]
    public async Task Restart_DefaultAndColumnCollations_ShouldKeepSeekAndUniqueSemantics()
    {
        string root = Path.Combine(Path.GetTempPath(), "cohesion-collation", Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("restart", Collation.CaseInsensitive, CancellationToken.None);
                await using var session = await database.CreateSessionAsync(CancellationToken.None);
                await Execute(session, "CREATE TABLE t (name TEXT UNIQUE, exact TEXT COLLATE binary, accent TEXT COLLATE case_accent_insensitive)");
                await Execute(session, "INSERT INTO t VALUES ('Alice', 'Alice', 'Élodie')");
                await Execute(session, "CREATE INDEX ix_accent ON t(accent)");
            }
            await using (var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions { RootPath = root }))
            {
                var database = await engine.OpenDatabaseAsync("restart", CancellationToken.None);
                var catalog = database.Catalog;
                catalog.DefaultCollation.ShouldBeSameAs(Collation.CaseInsensitive);
                catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
                table.Columns[0].Collation.ShouldBeNull();
                table.Columns[1].Collation.ShouldBeSameAs(Collation.Binary);
                table.Columns[2].Collation.ShouldBeSameAs(Collation.CaseAccentInsensitive);
                await using var session = await database.CreateSessionAsync(CancellationToken.None);
                (await Names(session, "SELECT name FROM t WHERE name = 'alice'")).ShouldBe(new[] { "Alice" });
                Metrics(session).AccessPath.ShouldStartWith("seek:");
                (await Names(session, "SELECT name FROM t WHERE exact = 'alice'")).ShouldBeEmpty();
                (await Names(session, "SELECT name FROM t WHERE accent = 'ELODIE'")).ShouldBe(new[] { "Alice" });
                Metrics(session).AccessPath.ShouldBe("seek:ix_accent");
                await SqlConstraintAssertions.ThrowAsync(() => Execute(session, "INSERT INTO t VALUES ('alice', 'other', 'other')"));
                await Execute(session, "CREATE TABLE inherited (name TEXT)");
                await Execute(session, "INSERT INTO inherited VALUES ('Bob')");
                (await Names(session, "SELECT name FROM inherited WHERE name = 'bob'")).ShouldBe(new[] { "Bob" });
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: binary default stays isolated from a folded database")]
    public async Task Database_Defaults_ShouldRemainIsolatedAndBinaryWhenUnspecified()
    {
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions());
        foreach (bool folded in new[] { true, false })
        {
            var database = folded
                ? await engine.CreateDatabaseAsync("folded", Collation.CaseInsensitive, CancellationToken.None)
                : await engine.CreateDatabaseAsync("binary", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await Execute(session, "CREATE TABLE t (name TEXT UNIQUE)");
            await Execute(session, "INSERT INTO t VALUES ('Alice')");
            (await Names(session, "SELECT name FROM t WHERE name = 'alice'")).Length.ShouldBe(folded ? 1 : 0);
            (await Names(session, "SELECT name FROM t WHERE 'Alice' = 'alice'")).Length.ShouldBe(folded ? 1 : 0);
            if (!folded)
            {
                await Execute(session, "INSERT INTO t VALUES ('alice')");
                (await Names(session, "SELECT name FROM t GROUP BY name ORDER BY name")).Length.ShouldBe(2);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: unknown collations and non-string column overrides reject clearly")]
    public async Task Execute_UnknownCollation_ShouldRejectBeforePublication()
    {
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("unsupported", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        (await Should.ThrowAsync<DatabaseException>(() => Execute(session, "CREATE TABLE bad (name TEXT COLLATE invariant UNIQUE)"))).Message.ShouldContain("Unknown or unsupported collation");
        (await Should.ThrowAsync<DatabaseException>(() => Execute(session, "SELECT 'x' COLLATE invariant"))).Message.ShouldContain("Unknown or unsupported collation");
        await Should.ThrowAsync<DatabaseException>(() => Execute(session, "CREATE TABLE bad_number (id INT COLLATE binary)"));
        database.Catalog.TryGetTable("dbo", "bad", out _).ShouldBeFalse();
        await Execute(session, "CREATE TABLE t (name TEXT)");
        await Execute(session, "INSERT INTO t VALUES ('Alice')");
        (await Names(session, "SELECT name FROM t WHERE name = 'Alice'")).ShouldBe(new[] { "Alice" });
    }

    private static async Task Execute(SqlDatabaseSession session, string sql)
        => await session.ExecuteAsync(SqlQueryRequest.FromSql(sql), CancellationToken.None);

    private static SqlStatementMetrics Metrics(SqlDatabaseSession session)
        => session.LastStatementMetrics.ShouldNotBeNull();

    private static async Task<string[]> Names(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(SqlQueryRequest.FromSql(sql), CancellationToken.None);
        var values = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            values.Add((string)row.GetValue(0)!);
        }
        return values.ToArray();
    }
}
