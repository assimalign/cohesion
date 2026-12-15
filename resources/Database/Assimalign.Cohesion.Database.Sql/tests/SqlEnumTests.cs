using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlEnumTests
{
    private const string create = "CREATE TYPE mood AS ENUM ('zulu','blue','red')";
    private static string Fixture(string name, [CallerFilePath] string file = "")
        => Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", name);

    [Theory(DisplayName = "Cohesion Test [Sql] - Enum SQL matches PostgreSQL labels, order and refusals")]
    [InlineData("EnumTypesPostgres16", 630)]
    [InlineData("EnumAlterPostgres16", 722)]
    public async Task Execute_EnumCases_ShouldMatchPostgres(string fixture, int cases)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var expected = File.ReadAllLines(Fixture(fixture + ".tsv"));
        var failures = new List<string>();
        int count = 0;
        foreach (string line in File.ReadLines(Fixture(fixture + ".sql")))
        {
            if (!line.StartsWith("SELECT '", StringComparison.Ordinal)) { continue; }
            string[] parts = line.Split("$q$");
            string sql = parts[1];
            string[] oracle = expected[count++].Split('\t');
            string name = oracle[0];
            line.ShouldStartWith($"SELECT '{name}',", Case.Sensitive);
            string wanted = oracle[1] switch
            {
                // Row constructors have no SQL value representation in this dialect.
                _ when name is "row-less" or "row-distinct" => "!CS01016",
                _ when name == "row-equal" => "!CS00003",
                "!42804" when name is "greatest-invalid-number" or "least-invalid-number" => "!CS02080",
                "!42704" => "!CS01052",
                "!42809" => "!CS01110",
                "!22023" => "!CS02112",
                "!42710" => "!CS03050",
                "!55000" => "!CS02113",
                "!42883" when fixture == "EnumAlterPostgres16" => "!CS01006",
                "!42601" when name is "values-width" or "values-insert-row-width" => "!CS00003",
                "!42601" or "!42P10" => "!CS05013",
                "!21000" when name == "values-scalar-many" => "!CS02046",
                "!21000" when name == "values-insert-update-twice" => "!CS05036",
                "!0A000" when name == "values-lock" => "!CS01090",
                "!42602" => "!CS02110",
                "!23505" => name == "duplicate-label" ? "!CS03050" : "!CS03037",
                "!22P02" => "!CS02022",
                "!42883" or "!42846" or "!42804" => "!CS02055",
                _ => oracle[1],
            };
            string actual;
            try
            {
                var result = await ExecuteAsync(session, sql);
                actual = "-";
                if (result is DatabaseResultSet set)
                {
                    await using (set)
                    {
                        var rows = new List<string>();
                        await foreach (var row in set.GetRowsAsync())
                        {
                            rows.Add(string.Join(",", Enumerable.Range(0, row.FieldCount).Select(i => row.GetValue(i) switch
                            {
                                null => "<NULL>", bool b => b ? "true" : "false",
                                var value => Convert.ToString(value, CultureInfo.InvariantCulture),
                            })));
                        }
                        actual = string.Join("|", rows);
                    }
                }
                else if (result.Status != DatabaseResultStatus.Success) { actual = "!" + result.Diagnostics.Single().Code; }
            }
            catch (DatabaseException failure)
            {
                actual = "!" + failure.Diagnostics.FirstOrDefault()?.Code;
                if (!wanted.StartsWith('!')) { actual += " " + failure.Message; }
            }
            if (actual != wanted) { failures.Add($"{name} expected [{wanted}], got [{actual}] for {sql}"); }
        }
        count.ShouldBe(expected.Length);
        count.ShouldBe(cases);
        failures.ShouldBeEmpty(string.Join("\n", failures));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum labels bisect prefixes and stop at the order key limit")]
    public void Between_AdjacentKeys_ShouldExtendOrRefuse()
    {
        byte[] left = [1], right = [1, 0, 1];
        for (int i = 0; i < 180; i++)
        {
            byte[] key = SqlEnumDefinition.Between(left, right);
            left.AsSpan().SequenceCompareTo(key).ShouldBeLessThan(0);
            key.AsSpan().SequenceCompareTo(right).ShouldBeLessThan(0);
            right = key;
        }
        var last = new byte[SqlEnumDefinition.MaxKeyLength];
        last[^1] = 1;
        var error = Should.Throw<DatabaseException>(() => SqlEnumDefinition.Between([], last));
        error.Diagnostics.Single().Code.ShouldBe("CS02111");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A closed format 44 heap and index survive refusal byte for byte")]
    public async Task Open_Format44_ShouldRefuseWithoutMutation()
    {
        string root = Path.Combine(Path.GetTempPath(), "enum-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(Fixture("EnumFormat44.zip"), root);
            var snapshot = FormatProbeCrash.Snapshot(root);
            await using var engine = SqlDatabaseEngine.Create("refuse", new() { RootPath = root });
            var error = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("format-db"));
            error.Diagnostics.ShouldContain(item => item.Code == "CS06041");
            error.Message.ShouldContain("uses data-storage format 44, but this engine supports only format 45");
            FormatProbeCrash.AssertUnchanged(root, snapshot);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Shuffled labels agree across comparison, hashing, binary keys, sort and range seek")]
    public async Task Compare_ShuffledEnum_ShouldAgreeWithIndex()
    {
        var labels = Enumerable.Range(0, 96).Select(i => $"s{i:D2}").ToArray();
        new Random(1795).Shuffle(labels);
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, $"CREATE TYPE stage AS ENUM ('{string.Join("','", labels)}')");
        var definition = database.Catalog.Domains.Single().Enum!;
        var values = labels.Select(label => definition.Convert(label)).ToArray();
        byte[][] keys = values.Select(value =>
        {
            var writer = new DatabaseKeyWriter();
            SqlRowCodec.AppendKeyValue(writer, DatabaseType.String, value, Collation.Binary);
            return writer.ToArray();
        }).ToArray();
        for (int i = 0; i < labels.Length; i++)
        {
            SqlTempRowCodec.TryEncode([definition.Read(values[i].Label.Id)], out var bytes).ShouldBeTrue();
            SqlTempRowCodec.TryDecode(bytes, out var row).ShouldBeTrue();
            var same = row.Single().ShouldBeOfType<SqlEnumValue>();
            SqlValueComparer.Compare(values[i], same).ShouldBe(0);
            SqlValueComparer.GetHashCode(values[i], Collation.Binary).ShouldBe(SqlValueComparer.GetHashCode(same, Collation.Binary));
            for (int j = 0; j < labels.Length; j++)
            {
                Math.Sign(SqlValueComparer.Compare(values[i], values[j])).ShouldBe(Math.Sign(i - j));
                Math.Sign(keys[i].AsSpan().SequenceCompareTo(keys[j])).ShouldBe(Math.Sign(i - j));
            }
        }

        await ExecuteAsync(session, "CREATE TABLE steps(v stage)");
        await ExecuteAsync(session, "INSERT INTO steps VALUES " + string.Join(",", labels.Order(StringComparer.Ordinal).Select(v => $"('{v}')")));
        (await RowsAsync(session, "SELECT v FROM steps ORDER BY v")).Select(row => row[0]).ShouldBe(labels);
        await ExecuteAsync(session, "CREATE TABLE copies(v stage)");
        await ExecuteAsync(session, "INSERT INTO copies SELECT v FROM steps");
        (await RowsAsync(session, "SELECT a.v FROM steps a JOIN copies b ON a.v=b.v ORDER BY a.v"))
            .Select(row => row[0]).ShouldBe(labels);
        session.LastStatementMetrics!.JoinAccessPaths.ShouldBe(["join-hash"]);
        var scans = new Dictionary<string, object?[]>();
        for (int start = 0; start < labels.Length - 4; start += 7)
        {
            string query = $"SELECT v FROM steps WHERE v >= '{labels[start]}' AND v < '{labels[start + 4]}' ORDER BY v";
            var rows = (await RowsAsync(session, query)).Select(row => row[0]).ToArray();
            rows.ShouldBe(labels.Skip(start).Take(4));
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(96);
            scans.Add(query, rows);
        }
        await ExecuteAsync(session, "CREATE UNIQUE INDEX ix ON steps(v)");
        foreach (var pair in scans)
        {
            (await RowsAsync(session, pair.Key)).Select(row => row[0]).ShouldBe(pair.Value);
            session.LastStatementMetrics!.AccessPath.ShouldBe("ordered:ix:forward");
            session.LastStatementMetrics.RecordsExamined.ShouldBe(4);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Stored enum contexts rebind after reopen and COPY emits text")]
    public async Task Open_StoredEnumExpressions_ShouldPreserveTypes()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            await ExecuteAsync(session, create);
            await ExecuteAsync(session, "CREATE DOMAIN calm AS mood CHECK (VALUE < 'red')");
            await ExecuteAsync(session, "CREATE FUNCTION echo_mood(x mood) RETURNS mood IMMUTABLE RETURN x");
            await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY, v mood DEFAULT 'blue' CHECK (v <> 'red'), c calm, g mood GENERATED ALWAYS AS (v) STORED)");
            await ExecuteAsync(session, "INSERT INTO t(id,c) VALUES(1,'zulu')");
            await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN extra mood DEFAULT 'red'");
            await ExecuteAsync(session, "CREATE INDEX partial_mood ON t(v) WHERE v < 'red'");
            await ExecuteAsync(session, "CREATE VIEW visible AS SELECT id,echo_mood(v) AS label,c,g,extra FROM t WHERE v < 'red'");
            await ExecuteAsync(session, "CREATE TABLE states(v mood PRIMARY KEY)");
            await ExecuteAsync(session, "INSERT INTO states VALUES('blue'),('zulu')");
        }

        await using var reopened = SqlDatabaseEngine.Create("enum", new() { StorageStrategy = storage.CaptureDurableImages() });
        var database = await reopened.OpenDatabaseAsync("db");
        await using var read = await database.CreateSessionAsync();
        (await RowsAsync(read, "SELECT * FROM visible")).Single().ShouldBe([1, "blue", "zulu", "blue", "red"]);
        (await RowsAsync(read, "SELECT v FROM states ORDER BY v")).Select(r => r[0]).ShouldBe(["zulu", "blue"]);
        (await RowsAsync(read, "SELECT echo_mood('blue') < 'red'")).Single()[0].ShouldBe(true);
        await RefusesAsync(read, "SELECT echo_mood('blue'::text)", "CS02055");
        await ExecuteAsync(read, "INSERT INTO t(id,v,c) VALUES(2,'zulu','blue')");
        (await RowsAsync(read, "SELECT g FROM visible WHERE id=2")).Single()[0].ShouldBe("zulu");
        await RefusesAsync(read, "INSERT INTO t(id,v) VALUES(3,'red')", "CS03038");
        await RefusesAsync(read, "INSERT INTO t(id,c) VALUES(3,'red')", "CS03038");
        await RefusesAsync(read, "INSERT INTO states VALUES('blue')", "CS03037");
        using var output = new MemoryStream();
        await read.CopyToAsync("COPY (SELECT v FROM states ORDER BY v) TO STDOUT", output);
        Encoding.UTF8.GetString(output.ToArray()).ShouldBe("zulu\nblue\n");
        using var direct = new MemoryStream();
        await read.CopyToAsync("COPY states TO STDOUT", direct);
        Encoding.UTF8.GetString(direct.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Order(StringComparer.Ordinal).ShouldBe(["blue", "zulu"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum literals in VALUES and sets inherit the common type")]
    public async Task Query_EnumSets_ShouldResolveLiterals()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        (await RowsAsync(session, "SELECT v FROM (VALUES ('red'::mood),('zulu'),(NULL)) AS t(v) ORDER BY v NULLS LAST"))
            .Select(r => r[0]).ShouldBe(["zulu", "red", null]);
        (await RowsAsync(session, "SELECT 'blue'::mood AS v UNION SELECT 'zulu' ORDER BY v"))
            .Select(r => r[0]).ShouldBe(["zulu", "blue"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum comparisons resolve literals in subqueries and NULLIF")]
    public async Task Query_EnumSubquery_ShouldResolveLiterals()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        (await RowsAsync(session, "SELECT 'blue' IN (SELECT 'blue'::mood), 'red' > ALL (SELECT 'blue'::mood)"))
            .Single().ShouldBe([true, true]);
        (await RowsAsync(session, "SELECT NULLIF('blue'::mood, 'red') < 'red', NULLIF('red', 'red'::mood)"))
            .Single().ShouldBe([true, null]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DROP TYPE removes a list including a type with no labels")]
    public async Task DropType_IndependentList_ShouldDropAll()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "CREATE TYPE empty_type AS ENUM ()");
        await ExecuteAsync(session, "DROP TYPE mood, empty_type RESTRICT");
        (await RowsAsync(session, "SELECT type_name FROM COHESION_SCHEMA.TYPES WHERE type_name IN ('mood','empty_type')"))
            .ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Script ownership and enum parameters survive catalog reload")]
    public async Task Open_EnumScript_ShouldPreserveLabelsAndLock()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        var seed = Builder();
        seed.Options.StorageStrategy = storage;
        await using (var engine = await seed.BuildAsync())
        {
            var database = await engine.OpenDatabaseAsync("app");
            await using var writer = await database.CreateSessionAsync();
            await ExecuteAsync(writer, "CREATE TABLE events(id INT, state mood)");
            await ExecuteAsync(writer, "CREATE UNIQUE INDEX event_order ON events(id DESC) INCLUDE (state)");
            await ExecuteAsync(writer, "INSERT INTO events VALUES (1,'zulu'),(2,'blue')");
        }

        var reopen = Builder();
        reopen.Options.StorageStrategy = storage.CaptureDurableImages();
        await using var reopened = await reopen.BuildAsync();
        var db = await reopened.OpenDatabaseAsync("app");
        await using var session = await db.CreateSessionAsync();
        var parameters = new Dictionary<string, object?> { ["value"] = "red", ["old"] = "blue" };
        await session.ExecuteAsync("UPDATE events SET state = @value WHERE state = @old", parameters);
        (await RowsAsync(session, "SELECT state FROM events ORDER BY id DESC")).Select(row => row[0]).ShouldBe(["red", "zulu"]);
        (await RowsAsync(session, "SELECT echo_state('zulu') < 'red'")).Single()[0].ShouldBe(true);
        (await RowsAsync(session, "SELECT 'amber'::mood < 'blue'")).Single()[0].ShouldBe(true);
        await RefusesAsync(session, "DROP TYPE mood", "CS03066");
        await RefusesAsync(session, "ALTER TYPE mood ADD VALUE 'green'", "CS03066");
        await RefusesAsync(session, "ALTER TYPE mood RENAME VALUE 'blue' TO 'green'", "CS03066");

        static SqlDatabaseEngineBuilder Builder()
        {
            var builder = SqlDatabaseEngine.CreateBuilder("enum");
            builder.AddDatabase("app", db => db.Script("types",
                create + "; ALTER TYPE mood ADD VALUE 'yellow' BEFORE 'blue';" +
                " ALTER TYPE mood ADD VALUE IF NOT EXISTS 'yellow'; ALTER TYPE mood RENAME VALUE 'yellow' TO 'amber';" +
                " CREATE FUNCTION echo_state(x mood) RETURNS mood IMMUTABLE RETURN x;"));
            return builder;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum assignment preserves type identity even for matching labels")]
    public async Task Execute_IndependentEnums_ShouldRejectMixedAssignments()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "CREATE TYPE paint AS ENUM ('red','blue')");
        await ExecuteAsync(session, "CREATE TABLE states(v mood, p paint)");
        await RefusesAsync(session, "UPDATE states SET v=p", "CS02055");
        await RefusesAsync(session, "INSERT INTO states(v) SELECT p FROM states", "CS02055");
        await RefusesAsync(session, "SELECT * FROM states WHERE p=v", "CS02055");
        await RefusesAsync(session, "SELECT p FROM states UNION SELECT v FROM states", "CS02055");
        await RefusesAsync(session, "CREATE TABLE items(v mood, g paint GENERATED ALWAYS AS (v) STORED)", "CS02055");
        await RefusesAsync(session, "CREATE FUNCTION wrong(v mood) RETURNS paint RETURN v", "CS02055");
        var failure = await RefusesAsync(session, "INSERT INTO states(v) VALUES ('Red')", "CS02022");
        failure.Message.ShouldContain("22P02");
        (await RowsAsync(session, "SELECT * FROM states")).ShouldBeEmpty();
        await ExecuteAsync(session, "INSERT INTO states(v,p) VALUES('red', 'blue')");
        await ExecuteAsync(session, "UPDATE states SET v=p::text::mood");
        (await RowsAsync(session, "SELECT v FROM states")).Single()[0].ShouldBe("blue");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DROP TYPE identifies dependencies before removing any listed type")]
    [InlineData("CREATE TABLE inventory(v mood)", "inventory")]
    [InlineData("CREATE DOMAIN calm AS mood", "calm")]
    [InlineData("CREATE VIEW moods AS SELECT 'red'::mood AS v", "moods")]
    [InlineData("CREATE FUNCTION echo_mood(x mood) RETURNS TEXT RETURN x::text", "echo_mood")]
    [InlineData("CREATE FUNCTION new_mood() RETURNS mood RETURN 'red'::mood", "new_mood")]
    [InlineData("CREATE FUNCTION happy() RETURNS TEXT RETURN 'red'::mood::text", "happy")]
    public async Task DropType_UsedType_ShouldNameDependent(string ddl, string dependent)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "CREATE TYPE free_type AS ENUM ('free')");
        await ExecuteAsync(session, ddl);

        var error = await RefusesAsync(session, "DROP TYPE free_type,mood RESTRICT", "CS03302");
        error.Message.ShouldContain(dependent);
        (await RowsAsync(session, "SELECT 'free'::free_type")).Single()[0].ShouldBe("free");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum system views report declarations, labels, columns and ownership")]
    public async Task Query_EnumCatalog_ShouldReportOwnership()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("enum");
        builder.AddDatabase("app", db => db.Script("types", "CREATE TYPE fixed_mood AS ENUM ('quiet');"));
        await using var engine = await builder.BuildAsync();
        var db = await engine.OpenDatabaseAsync("app");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "CREATE TABLE t(v mood)");

        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.TYPES WHERE type_name='mood'"))
            .Single().ShouldBe(["mood", "ENUM", "NO", "YES", "Adhoc", null, null]);
        (await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.DOMAINS WHERE domain_name='mood'")).ShouldBeEmpty();
        var rows = await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.ENUM_LABELS ORDER BY type_name,position");
        rows[0].ShouldBe(["fixed_mood", "quiet", 1L, "Schema", "app"]);
        rows[1].ShouldBe(["mood", "zulu", 1L, "Adhoc", null]);
        rows[3].ShouldBe(["mood", "red", 3L, "Adhoc", null]);
        (await RowsAsync(session, "SELECT object_name,owner FROM COHESION_SCHEMA.OBJECT_OWNERSHIP WHERE object_type='TYPE' ORDER BY object_name"))
            .ShouldBe([["fixed_mood", "Schema"], ["mood", "Adhoc"]]);
        (await RowsAsync(session, "SELECT data_type FROM INFORMATION_SCHEMA.COLUMNS WHERE table_name='t'"))
            .Single()[0].ShouldBe("USER-DEFINED");
        await RefusesAsync(session, "DROP TYPE fixed_mood", "CS03066");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cached casts see a fresh enum after DROP and CREATE")]
    public async Task Plan_EnumReplacement_ShouldDiscardCachedOrder()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        const string query = "SELECT 'zulu'::mood < 'blue'::mood";
        await ExecuteAsync(session, create);
        var hits = new List<bool>();
        db.PlanCache.Planned = (_, hit) => hits.Add(hit);
        (await RowsAsync(session, query)).Single()[0].ShouldBe(true);
        (await RowsAsync(session, query)).Single()[0].ShouldBe(true);
        hits.ShouldBe([false, true]);
        await ExecuteAsync(session, "DROP TYPE IF EXISTS absent, mood");
        await RefusesAsync(session, query, "CS02010");
        await ExecuteAsync(session, "CREATE TYPE mood AS ENUM ('blue','zulu')");
        (await RowsAsync(session, query)).Single()[0].ShouldBe(false);
        hits.Last().ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum DDL follows explicit transaction admission for domains")]
    public async Task Execute_EnumDdlInTransaction_ShouldRefuse()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "BEGIN");
        ulong generation = db.Catalog.DdlGeneration;
        foreach (string ddl in new[] { "DROP TYPE mood", "CREATE TYPE other_mood AS ENUM ()",
            "ALTER TYPE mood ADD VALUE 'green'", "ALTER TYPE mood RENAME VALUE 'red' TO 'cyan'" })
        {
            (await ExecuteAsync(session, ddl)).Diagnostics.Single().Code.ShouldBe("CS04003");
        }
        await ExecuteAsync(session, "ROLLBACK");
        db.Catalog.DdlGeneration.ShouldBe(generation);
        await RefusesAsync(session, "SELECT 'green'::mood", "CS02022");
        (await RowsAsync(session, "SELECT 'red'::mood")).Single()[0].ShouldBe("red");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON and JSONB constructors emit enum labels as strings")]
    public async Task Query_EnumJson_ShouldSerializeLabel()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        var row = (await RowsAsync(session, "SELECT JSON_OBJECT('key' VALUE 'red'::mood), to_jsonb('red'::mood)")).Single();
        row[0].ShouldBe("{\"key\" : \"red\"}");
        row[1].ShouldBeOfType<byte[]>().ShouldBe("\"red\""u8.ToArray());
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Enum array elements refuse during binding")]
    [InlineData("ARRAY[COALESCE(v,'blue')]")]
    [InlineData("ARRAY[v]::TEXT[]")]
    [InlineData("ARRAY(SELECT echo_mood(v) FROM t)")]
    [InlineData("ARRAY(SELECT LAG(v) OVER (ORDER BY v) FROM t)")]
    [InlineData("v = ANY(ARRAY[COALESCE(v,'blue')])")]
    [InlineData("array_agg(v)")]
    [InlineData("array_agg(COALESCE(v,'blue'))")]
    [InlineData("array_agg(CASE WHEN v IS NULL THEN 'blue' ELSE v END)")]
    [InlineData("array_agg(LEAST(v,'red'))")]
    [InlineData("array_agg(GREATEST(v,'red'))")]
    [InlineData("array_agg(NULLIF(v,'blue'))")]
    [InlineData("array_agg((SELECT 'red'::mood))")]
    [InlineData("array_agg(echo_mood(v))")]
    [InlineData("array_agg(COALESCE(v,'blue')) OVER ()")]
    [InlineData("array_agg(MIN(v)) OVER ()")]
    [InlineData("array_append(ARRAY['blue'], 'red'::mood)")]
    [InlineData("array_prepend(v, ARRAY['blue'])")]
    [InlineData("ARRAY['blue'] || v")]
    [InlineData("v || ARRAY['blue']")]
    [InlineData("array_cat(ARRAY['blue'], ARRAY[echo_mood(v)])")]
    [InlineData("array_cat(ARRAY['blue'], v)")]
    [InlineData("array_cat(LEAST(v,'red'), ARRAY['blue'])")]
    [InlineData("array_position(ARRAY['red'], v)")]
    [InlineData("array_positions(ARRAY['red'], v)")]
    [InlineData("array_remove(ARRAY['red'], v)")]
    [InlineData("array_replace(ARRAY['red'], v, 'blue')")]
    [InlineData("array_replace(ARRAY['red'], 'red', v)")]
    [InlineData("array_append(ARRAY['blue'], LEAD('blue', 1, v) OVER (ORDER BY v))")]
    public async Task Plan_EnumArrayElement_ShouldRefuse(string expression)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "CREATE TABLE t(v mood)");
        await ExecuteAsync(session, "CREATE FUNCTION echo_mood(x mood) RETURNS mood IMMUTABLE RETURN x");
        await RefusesAsync(session, $"EXPLAIN SELECT {expression} FROM t", "CS02096");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array and regexp text arguments use the enum label")]
    [InlineData("SELECT array_to_string(ARRAY['a','b'], 'red'::mood)", "aredb")]
    [InlineData("SELECT array_to_string(ARRAY['a',NULL], ',', v) FROM t", "a,red")]
    [InlineData("SELECT string_to_array(COALESCE(v,'blue'), 'e')::text FROM t", "{r,d}")]
    [InlineData("SELECT string_to_array('aredb', v)::text FROM t", "{a,b}")]
    [InlineData("SELECT string_to_array('a,red', ',', 'red'::mood)::text", "{a,NULL}")]
    [InlineData("SELECT m::text FROM regexp_matches('red'::mood, '(.)') u(m)", "{r}")]
    [InlineData("SELECT m::text FROM t, regexp_matches('red', NULLIF(v,'blue')) u(m)", "{red}")]
    [InlineData("SELECT x FROM t, regexp_split_to_table(LEAST(v,'red'), 'e') u(x)", "r", "d")]
    [InlineData("SELECT x FROM regexp_split_to_table('aredb', 'red'::mood) u(x)", "a", "b")]
    [InlineData("SELECT regexp_match('red','red'::mood)::text", "{red}")]
    [InlineData("SELECT regexp_split_to_array('aredb','red'::mood)::text", "{a,b}")]
    [InlineData("SELECT array_agg(v::text)::text FROM t", "{red}")]
    public async Task Query_EnumTextArgument_ShouldUseLabel(string sql, params string[] expected)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "CREATE TABLE t(v mood)");
        await ExecuteAsync(session, "INSERT INTO t VALUES ('red')");
        var rows = await RowsAsync(session, sql);
        rows.Select(row => row.Single().ShouldBeOfType<string>()).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Unsupported enum operations refuse with stable codes")]
    [InlineData("CREATE TABLE lists(xs mood[])", "CK00001")]
    [InlineData("SELECT '{}'::mood[]", "CK00001")]
    [InlineData("SELECT ARRAY['red'::mood]", "CS02096")]
    [InlineData("SELECT json_build_array('red'::mood)", "CS01016")]
    [InlineData("EXPLAIN SELECT v = ANY(ARRAY['red']) FROM t", "CS02055")]
    [InlineData("EXPLAIN SELECT v = ALL(ARRAY['red']) FROM t", "CS02055")]
    [InlineData("EXPLAIN SELECT * FROM regexp_matches('red','r','red'::mood)", "CS02089")]
    [InlineData("EXPLAIN SELECT * FROM regexp_split_to_table('red','e','red'::mood)", "CS02089")]
    [InlineData("ALTER TABLE t ALTER COLUMN v TYPE TEXT", "CK00001")]
    [InlineData("ALTER TABLE t ALTER COLUMN s TYPE mood USING s::mood", "CK00001")]
    [InlineData("DROP TYPE mood CASCADE", "CK00001")]
    [InlineData("SELECT enum_range(NULL::mood)", "CK00001")]
    [InlineData("SELECT enum_range(NULL::mood, 'red'::mood)", "CK00001")]
    [InlineData("ALTER TYPE mood ADD VALUE 'zulu'", "CS03050")]
    [InlineData("ALTER TYPE mood RENAME VALUE 'missing' TO 'blue'", "CS02112")]
    [InlineData("ALTER TYPE mood ADD VALUE 'n' AFTER 'Blue'", "CS02112")]
    [InlineData("ALTER TYPE mood ADD VALUE 'a\0b'", "CS02110")]
    [InlineData("ALTER TYPE mood RENAME VALUE 'red' TO 'a\0b'", "CS02110")]
    [InlineData("ALTER TYPE text ADD VALUE 'green'", "CS01110")]
    [InlineData("ALTER TYPE missing ADD VALUE 'green'", "CS01052")]
    [InlineData("DROP TYPE missing", "CS01052")]
    [InlineData("INSERT INTO t(v) VALUES (1)", "CS02055")]
    [InlineData("INSERT INTO t(v) VALUES ('red'::TEXT)", "CS02055")]
    [InlineData("SELECT v FROM t WHERE v='Red'", "CS02022")]
    [InlineData("COPY t FROM STDIN", "CK00001")]
    [InlineData("CREATE TABLE virtuals(v mood, g mood GENERATED ALWAYS AS (v) VIRTUAL)", "CS03090")]
    public async Task Execute_UnsupportedEnum_ShouldRefuse(string sql, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "CREATE TABLE t(v mood,s TEXT)");
        await RefusesAsync(session, sql, code);
    }

    private enum State { Active = 7 }
    private sealed record Item(int Id, State Status);
    private sealed record Extra(int Id);

    private static SqlSchema Items(string type, bool additionalTable = false)
        => SqlSchema.Create("app", schema =>
        {
            schema.AllowDestructiveChanges();
            if (additionalTable) { schema.Table<Extra>("extra", table => table.Key(row => row.Id)); }
            schema.Table<Item>("items", table =>
            {
                table.Key(row => row.Id);
                table.Column(row => row.Status, type);
            });
        });

    [Theory(DisplayName = "Cohesion Test [Sql] - CLR enums retain their numeric storage over domains and built-in types")]
    [InlineData("status_code")]
    [InlineData("INTEGER")]
    public async Task Build_ClrEnum_ShouldProvisionNumericType(string type)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("enum");
        builder.Types.Add(SqlType.CreateDomain("status_code", SqlType.Integer));
        builder.AddDatabase(Items(type));
        await using var engine = await builder.BuildAsync();
        var db = await engine.OpenDatabaseAsync("app");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, "INSERT INTO items(Id,Status) VALUES (1,7)");
        (await RowsAsync(session, "SELECT Status FROM items")).Single()[0].ShouldBe((int)State.Active);
        db.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        table.FindColumn("Status")!.DomainName.ShouldBe(type == "status_code" ? type : null);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Schema apply rejects an enum before creating or altering any table")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplySchema_NamedEnum_ShouldRefuseBeforeDdl(bool migrate)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("app");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        if (migrate)
        {
            await db.ApplySchemaAsync(Items("INTEGER").Compile());
            await ExecuteAsync(session, "INSERT INTO items(Id,Status) VALUES (1,7)");
        }
        var marker = db.Catalog.SchemaState;
        var generation = db.Catalog.DdlGeneration;
        var desired = Items("mood", additionalTable: true).Compile();
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await db.ApplySchemaAsync(desired));
        error.Diagnostics.Single().Code.ShouldBe("CS05057");
        db.Catalog.SchemaState.ShouldBe(marker);
        db.Catalog.DdlGeneration.ShouldBe(generation);
        db.Catalog.TryGetTable("dbo", "extra", out _).ShouldBeFalse();
        db.Catalog.TryGetTable("dbo", "items", out _).ShouldBe(migrate);
        if (migrate) { (await RowsAsync(session, "SELECT Status FROM items")).Single()[0].ShouldBe(7); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A compiled column cannot adopt a SQL enum through a custom type name")]
    public void ResolveColumnType_CompiledEnum_ShouldRefuse()
    {
        var type = SqlType.CreateEnum(SqlEnumDefinition.Create("mood", ["red"]));
        var types = new SqlTypeCatalog([type], []);
        var column = new Schema.CompiledSchemaColumn("v", DatabaseType.String, true, CustomType: "mood");
        var failure = Should.Throw<DatabaseException>(() => SqlSchemaProvisioner.ResolveColumnType(column, types, out _));
        failure.Diagnostics.Single().Code.ShouldBe("CS05057");
    }

    internal static async Task<DatabaseException> RefusesAsync(SqlDatabaseSession session, string sql, string code)
    {
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (await ExecuteAsync(session, sql) is DatabaseResultSet result)
            {
                await using (result) { await foreach (var row in result.GetRowsAsync()) { } }
            }
        });
        error.Diagnostics.First().Code.ShouldBe(code, sql + " " + error.Message);
        return error;
    }
}
