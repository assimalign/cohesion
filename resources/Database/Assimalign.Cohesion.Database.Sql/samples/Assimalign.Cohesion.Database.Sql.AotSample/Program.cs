using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.AotSample;

/// <summary>
/// The NativeAOT guard for the SQL engine's function ABI and its types. It registers a typed scalar of each
/// <c>Create</c> arity, a typed aggregate over a reference-type state, a hand-written scalar and
/// aggregate leaf, and a strict and a non-strict function; a domain with a check and a domain with
/// application casts to and from it; declares a schema whose <c>table.Check</c> calls a registered
/// function and whose column is of a domain; and runs the same statements in process and over the
/// wire through <c>Sql.Client</c>. It prints one line per check and exits 1 when any fails, so a
/// trimmed or AOT-compiled build that loses a code path fails the run, not only the build.
/// </summary>
internal static class Program
{
    private const string engineName = "aot-sql";
    private const string databaseName = "aot";

    private const string projection =
        "SELECT Id, slugify(Name) AS slug, scaled(Score, 1.5) AS scaled, in_range(Score, 50, 150) AS ranged, " +
        "describe(Name, Score, Active, Token) AS described, clamp(Score, 0, 150) AS clamped, is_missing(Note) AS missing, " +
        "slugify(Note) AS note_slug, or_none(Note) AS note_or FROM customers ORDER BY Id";

    private const string aggregates = "SELECT product(Score) AS p, median(Score) AS m, join_names(Name) AS names, COUNT(*) AS c FROM customers";
    private const string groupingSets = "SELECT Active,GROUPING(Active),GROUPING_ID(Active),COUNT(*),SUM(Score) FILTER(WHERE Score>0) " +
        "FROM customers GROUP BY DISTINCT GROUPING SETS ((Active),(),()) ORDER BY GROUPING(Active),Active";
    private const string outerGrouping = "SELECT Active,(SELECT GROUPING(customers.Active) GROUP BY customers.Active)," +
        "(SELECT GROUPING_ID(customers.Active)),COUNT(*) FROM customers GROUP BY ROLLUP(Active) ORDER BY GROUPING(Active),Active";
    private const string aggregateFilter = "SELECT COUNT(*) FILTER (WHERE Score > 0), " +
        "SUM(1/0) FILTER (WHERE FALSE), BOOL_AND(Score > 0), BOOL_OR(Score > 150), EVERY(Score > 0), " +
        "VAR_SAMP(Score), VARIANCE(Score), STDDEV_POP(Score), VAR_POP(CAST(Score AS DOUBLE PRECISION)), " +
        "VAR_POP(CASE WHEN Score=100 THEN 1 ELSE CAST(3 AS DOUBLE PRECISION) END) FROM customers";

    private const string mergeBinding = "MERGE INTO default_guard AS t USING default_guard AS s ON t.id=s.id " +
        "WHEN MATCHED THEN UPDATE SET note=s.id WHEN NOT MATCHED THEN INSERT DEFAULT VALUES " +
        "WHEN NOT MATCHED BY SOURCE THEN DELETE RETURNING merge_action(),t.id,s.id";

    private const string registered = "SELECT FUNCTION_NAME FROM COHESION_SCHEMA.FUNCTIONS WHERE IS_BUILT_IN = 'NO' ORDER BY FUNCTION_NAME";

    private static readonly object?[][] _projection =
    [
        [1L, "ada-lovelace", 150.0m, true, "Ada Lovelace:100:on:00000001000000000000000000000000", 100L, true, null, "none"],
        [2L, "grace-hopper", 300.0m, false, "Grace Hopper:200:off:00000002000000000000000000000000", 150L, false, "admiral", "admiral"],
    ];

    private static readonly object?[][] _aggregates = [[20000L, 150.0, "Ada Lovelace,Grace Hopper", 2L]];

    private static readonly object?[][] _registered =
        [["clamp"], ["describe"], ["in_range"], ["is_missing"], ["join_names"], ["median"], ["or_none"], ["product"], ["scaled"], ["slugify"], ["sql_increment"]];

    // E3: a domain column, an application's casts to and from the cents domain (the inner CAST tells
    // the outer one its source is cents), built-in casts from text to DATE and from UUID to canonical TEXT.
    private const string domains =
        "SELECT Email, CAST(CAST(Score AS cents) AS TEXT) AS shown, CAST('$4.56' AS cents) AS parsed, " +
        "CAST('2026-02-01' AS DATE) AS day, CAST(Token AS TEXT) AS token FROM customers ORDER BY Id";

    private static readonly object?[][] _domains =
    [
        ["ada@example.com", "$1.00", 456L, new DateOnly(2026, 2, 1), "00000001-0000-0000-0000-000000000000"],
        ["grace@example.com", "$2.00", 456L, new DateOnly(2026, 2, 1), "00000002-0000-0000-0000-000000000000"],
    ];

    private const string allCasts = "SELECT CAST(CAST('0.8455124082255701' AS DOUBLE PRECISION) AS NUMERIC), " +
        "CAST(DATE '2024-01-01' AS TIMESTAMP), CAST(TIMESTAMPTZ '2024-01-01 01:00:00+02:00' AS TIME), " +
        "CAST(TIME '01:02:03' AS INTERVAL), CAST(CAST('\\x00ff' AS BYTEA) AS TEXT), " +
        "CAST(CAST('{\"雪\":1}' AS JSONB) AS JSON), TRUE || '', " +
        "CAST(CAST('1.0000000596046448' AS REAL) AS TEXT) FROM customers WHERE Id = 1";
    private static readonly object?[][] _allCasts =
        [[0.8455124082255701m, new DateTime(2024, 1, 1), new TimeOnly(23, 0), new TimeSpan(1, 2, 3), "\\x00ff", "{\"雪\": 1}", "TRUE", "1.0000001"]];

    private const string jsonAccess = "SELECT '{\"a\":[\"café\",null,3]}'::JSON->'a'->>0, " +
        "'{\"a\":[\"café\",null,3]}'::JSONB->'a'->-1, 'null'::JSON->>0, " +
        "'broken' IS NOT JSON VALUE, '{}' IS JSON OBJECT, 'null' IS JSON SCALAR, NULL IS NOT JSON, " +
        "'12.5'::JSONB::INT, 'true'::JSON::BOOLEAN, 'null'::JSONB::NUMERIC";
    private static readonly object?[][] _jsonAccess = [["café", Encoding.UTF8.GetBytes("3"), null, true, true, true, null, 13, true, null]];
    private const string jsonPaths = "SELECT JSON_VALUE('{\"a\":12}', '$.a' RETURNING INT), " +
        "JSON_QUERY('[1,null,3]', '$[*]' WITH WRAPPER), JSON_EXISTS('{}', 'strict $.a' UNKNOWN ON ERROR), " +
        "JSON_VALUE('{}', '$.missing' DEFAULT 'empty' ON EMPTY), JSON_QUERY('\"café\"', '$' RETURNING TEXT OMIT QUOTES)";
    private static readonly object?[][] _jsonPaths = [[12, Encoding.UTF8.GetBytes("[1, null, 3]"), null, "empty", "café"]];

    private const string predicates = "SELECT NULL IS NOT DISTINCT FROM NULL, 1 IS DISTINCT FROM NULL, " +
        "NULL IS UNKNOWN, FALSE IS NOT TRUE, 1 = 1 IS TRUE, '50%' LIKE '50X%' ESCAPE 'X', " +
        "'a%' COLLATE case_accent_insensitive LIKE 'aé%' ESCAPE 'é', " +
        "'A%' LIKE 'aX%' ESCAPE 'X' COLLATE case_insensitive, " +
        "(TRUE || 'tail') LIKE TRUE || '%' ESCAPE '', " +
        "'가' COLLATE case_accent_insensitive LIKE '_', '%é' COLLATE case_accent_insensitive NOT LIKE '!%_' ESCAPE '!', " +
        "1 IN (1) IN (TRUE), 1 NOT IN (2) BETWEEN FALSE AND TRUE, " +
        "1 IN (SELECT 1 FROM customers WHERE Id = 1) IN (TRUE), " +
        "1 NOT IN (SELECT 2 FROM customers WHERE Id = 1) BETWEEN FALSE AND TRUE, " +
        "'เก' COLLATE case_insensitive LIKE 'เก', 'ເກ' COLLATE case_insensitive LIKE 'ເກ', " +
        "CAST('a' AS CHAR(3)) IS NOT DISTINCT FROM 'a', " +
        "NOT EXISTS (SELECT Id FROM customers WHERE Id < 0) IS TRUE, " +
        "'A%' ILIKE 'aX%' ESCAPE 'X', 'É' COLLATE case_accent_insensitive ILIKE 'e', " +
        "'A' COLLATE case_insensitive NOT ILIKE 'b', NULL ILIKE '%', -'7'::INT, '7'::TEXT::INT FROM customers WHERE Id = 1";
    private static readonly object?[][] _predicates = [[true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, null, -7L, 7]];

    private const string characters = "SELECT c, CAST(c AS TEXT), LENGTH(c), c || 'b', c LIKE 'a' FROM fixed_codes WHERE c = 'a'";
    private static readonly object?[][] _characters = [["a  ", "a", 1, "ab", false]];

    private const string bitwise = "SELECT 1 | 2 & 3, 5 # 3, ~1::SMALLINT, 1 << 32, (-8)::BIGINT >> 65, NULL & 1, ~1 + 2";
    private static readonly object?[][] _bitwise = [[3, 6, (short)-2, 1, -4L, null, -4L]];

    // 100,000 characters do not fit in a row, so the row keeps a pointer to them.
    private static readonly string _largeText = string.Concat(Enumerable.Range(0, 20_000).Select(static number => number.ToString("D5", CultureInfo.InvariantCulture)));
    private const string typeAliases = "SELECT n, CAST(s AS CHARACTER VARYING(5)), CAST(f AS DOUBLE PRECISION), " +
        "CAST(NULL AS DATETIME2), CAST(NULL AS DATETIMEOFFSET), CAST(NULL AS UNIQUEIDENTIFIER) FROM type_aliases";
    private static readonly object?[][] _typeAliases = [["ab ", "text", 1.5d, null, null, null]];

    private const string t1Scalars = "SELECT REVERSE('A😀b'), SUBSTRING('A😀b' FROM 2 FOR 1), ROUND(2.5), NULLIF(1, 1), " +
        "EXTRACT(YEAR FROM DATE '2024-03-04'), DATE_TRUNC('month', DATE '2024-03-04'), DATE '2024-03-04' + INTERVAL '1' DAY, " +
        "CURRENT_TIMESTAMP = NOW(), CURRENT_DATE = CAST(LOCALTIMESTAMP AS DATE), GEN_RANDOM_UUID() <> GEN_RANDOM_UUID() FROM customers WHERE Id = 1";
    private static readonly object?[][] _t1Scalars = [["b😀A", "😀", 3m, null, 2024m, new DateOnly(2024, 3, 1), new DateTime(2024, 3, 5), true, true, true]];

    private const string typedLiterals = "SELECT DATE '2024-01-01', TIME '10:20:30.1234567', " +
        "TIMESTAMP '2024-01-01 10:00:00', TIMESTAMPTZ '2024-01-01 12:00:00+02:00', " +
        "INTERVAL 'P1DT2H', X'00ff', N'héllo' FROM customers WHERE Id = 1";
    private static readonly object?[][] _typedLiterals =
    [[new DateOnly(2024, 1, 1), new TimeOnly(10, 20, 30).Add(TimeSpan.FromTicks(1234567)),
        new DateTime(2024, 1, 1, 10, 0, 0), new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.FromHours(2)),
        TimeSpan.FromHours(26), new byte[] { 0, 255 }, "héllo"]];

    // E3: a CAST no registered cast performs is refused while planning, rows or not.
    private const string expandedJoin = "SELECT a.Id, c.Id FROM customers a JOIN customers b USING (Id) " +
        "LEFT JOIN customers c ON b.Id = c.Id AND c.Id = 1 ORDER BY a.Id";

    private const string fullGroup = "SELECT Id, COUNT(*) FROM customers a FULL JOIN (SELECT CAST(3 AS BIGINT) AS Id) b USING(Id) GROUP BY Id ORDER BY Id";
    private const string fullJoin = "SELECT Id, a.Id, b.Id FROM customers a FULL JOIN (SELECT CAST(3 AS BIGINT) AS Id) b USING(Id) ORDER BY 1";
    private const string rightJoin = "SELECT a.Id, b.Id FROM customers a RIGHT OUTER JOIN customers b ON a.Id = b.Id AND a.Id = 1 ORDER BY b.Id";
    private const string crossJoin = "SELECT COUNT(*) FROM customers a, customers b CROSS JOIN customers c";
    private static readonly string _largeJoin = "SELECT r0.Id,r11.Id FROM " +
        "large_join_input r0,large_join_input r1," + string.Join(',', Enumerable.Range(2, 10).Select(i => $"large_join_seed r{i}")) + " WHERE " +
        string.Join(" AND ", Enumerable.Range(1, 11).Select(i => $"r{i - 1}.k=r{i}.k"));
    private const string correlatedRows = "SELECT c.Id, (SELECT other.Score FROM customers other WHERE other.Id = c.Id) FROM customers c " +
        "WHERE EXISTS (SELECT other.Id FROM customers other WHERE other.Id = c.Id) AND c.Id IN (SELECT other.Id FROM customers other WHERE other.Id = c.Id) ORDER BY c.Id";
    private const string correlatedCardinality = "SELECT (SELECT other.Id FROM customers other WHERE other.Id = c.Id OR c.Id = 2) FROM customers c ORDER BY c.Id";

    private const string setOperations = "(SELECT Id FROM customers UNION ALL SELECT Id FROM customers) EXCEPT ALL " +
        "(SELECT Id FROM customers INTERSECT SELECT Id FROM customers) ORDER BY 1 OFFSET 1 ROW FETCH NEXT ROW ONLY";

    private const string lateralJoin = "SELECT c.Id, d.i FROM customers c LEFT JOIN LATERAL (SELECT c.Id WHERE c.Id=1) d(i) ON TRUE ORDER BY c.Id";
    private const string derivedJoin = "SELECT d.key_id FROM customers c JOIN (SELECT Id FROM customers WHERE Id = 1) d (key_id) ON c.Id = d.key_id";

    private const string cannotCast = "SELECT CAST(Active AS DATE) FROM customers WHERE Id < 0";

    private static int _passed;
    private static int _failed;

    private static async Task RunSchemaScriptsAsync()
    {
        var schema = SqlSchema.Create("store", db => db.Schema(s => s.Table("customers", table =>
        {
            table.Column("Id").BigintType().NotNull();
            table.Constraint("PK_customers").PrimaryKey("Id");
        })));
        var builder = SqlDatabaseEngine.CreateBuilder("aot-migrations");
        await using var engine = await builder.AddDatabase(schema).BuildAsync();
        var database = await engine.OpenDatabaseAsync("store");
        await using var session = await database.CreateSessionAsync();
        Check("schema script applied", await RowsAsync(session, "SELECT digest FROM dbo.__cohesion_schema WHERE part = 0"),
            [[schema.Compile().Hash]]);
    }

    private static async Task RunChangeLogAsync(CancellationToken cancellationToken = default)
    {
        string root = Directory.CreateTempSubdirectory("cohesion-changelog-").FullName;
        SqlDatabaseEngineBuilder Builder(bool upgraded)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("aot-changelog");
            builder.Options.RootPath = root;
            builder.AddDatabase("legacy", database =>
            {
                const string create = "CREATE TABLE products (id INT)";
                if (!upgraded) { database.Script("products", create); }
                else { database.ChangeLog(log => log.ChangeSet("products").Sql(create)); }
            });
            return builder.AddDatabase("store", database => database.Schema(schema => schema.Table("items", table =>
            {
                table.Column("id").IntType().NotNull();
                table.Constraint("PK_items").PrimaryKey("id");
            })).ChangeLog(log =>
            {
                log.ChangeSet("items").Sql("CREATE TABLE items (id INT, CONSTRAINT PK_items PRIMARY KEY (id))");
                log.ChangeSet("seed").Sql("INSERT INTO items VALUES (1)");
                if (upgraded)
                { log.ChangeSet("more").Sql("INSERT INTO items VALUES (2)").Rollback("DELETE FROM items WHERE id = 2"); }
                else { log.AllowRollback(); }
            }));
        }
        try
        {
            await using (var first = await Builder(upgraded: false).BuildAsync(cancellationToken)) { }
            await using (var restarted = await Builder(upgraded: true).BuildAsync(cancellationToken))
            {
                var database = await restarted.OpenDatabaseAsync("store", cancellationToken);
                await using var session = await database.CreateSessionAsync(cancellationToken);
                Check("change log after restart", await RowsAsync(session,
                    "SELECT id, run FROM dbo.__cohesion_changes ORDER BY position", cancellationToken),
                    [["items", 1L], ["seed", 1L], ["schema", 1L], ["more", 2L], ["schema", 2L]]);
                var legacy = await restarted.OpenDatabaseAsync("legacy", cancellationToken);
                await using var adopted = await legacy.CreateSessionAsync(cancellationToken);
                Check("adopt an existing table", await RowsAsync(adopted,
                    "SELECT id, outcome FROM dbo.__cohesion_changes", cancellationToken), [["products", "Adopted"]]);
            }
            await using var earlier = await Builder(upgraded: false).BuildAsync(cancellationToken);
            var store = await earlier.OpenDatabaseAsync("store", cancellationToken);
            await using var restored = await store.CreateSessionAsync(cancellationToken);
            Check("roll back newer rows", await RowsAsync(restored, "SELECT id FROM items", cancellationToken), [[1]]);
            Check("record the rollback", await RowsAsync(restored,
                "SELECT id, run FROM dbo.__cohesion_changes WHERE outcome = 'RolledBack'", cancellationToken), [["more", 3L]]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task RunScriptsAsync()
    {
        await using var engine = await SqlDatabaseEngine.CreateBuilder("aot-scripts")
            .AddDatabase("scripts", database => database
                .Script("create", "CREATE TABLE items (id INT)")
                .Scripts(static async (session, receipts, token) =>
                {
                    Check("supplier sees no earlier receipts", receipts.Count, 0);
                    Check("supplier can read", await RowsAsync(session, "SELECT 1", token), [[1L]]);
                    return [new SqlScript("insert", "INSERT INTO items VALUES (42)")];
                }))
            .BuildAsync();
        var database = await engine.OpenDatabaseAsync("scripts");
        await using var session = await database.CreateSessionAsync();
        Check("supplied script follows static script", await RowsAsync(session, "SELECT id FROM items"), [[42]]);
    }

    private static async Task<int> Main()
    {
        Console.WriteLine($"aot={!RuntimeFeature.IsDynamicCodeSupported} os={Environment.OSVersion.VersionString}");
        try
        {
            var listener = new InMemoryConnectionListener();
            await using (var engine = await BuildAsync(listener))
            {
                await RunInProcessAsync(engine);
                await RunOverTheWireAsync(listener);
            }

            await listener.DisposeAsync();
            await RunScriptsAsync();
            await RunSchemaScriptsAsync();
            await RunChangeLogAsync();
            await RunMigrationAsync();
            await RunTempSpaceAsync();
            await RunSpilledOrderAsync();
            Check("posting store: insert, read, delete and reopen", await PostingStoreSmoke.RunAsync(), true);
        }
        catch (Exception exception)
        {
            Fail("unexpected failure", exception.ToString());
        }

        Console.WriteLine($"smoke: {(_failed == 0 ? "passed" : "FAILED")} {_passed} of {_passed + _failed} checks (in process and over the wire)");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunSpilledOrderAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "cohesion-sql-sort-aot-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("aot-sort");
            builder.Options.RootPath = root; builder.Options.StatementMemoryBudget = 262144;
            builder.Functions.Add(SqlScalarFunction.Create("observe_value", (long value) => value));
            await using var engine = await builder.BuildAsync();
            var database = await engine.CreateDatabaseAsync("sort");
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE t(id INT,k INT)");
            for (int first = 0; first < 4000; first += 200)
            { await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(first, 200).Select(i => $"({i},{3999 - i})"))); }
            await using (var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT id,k FROM t ORDER BY k LIMIT 2500 OFFSET 10"))
            {
                Check("spilled ORDER BY has files", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length > 0, true);
                for (int read = 0; read < 2; read++)
                {
                    int count = 0;
                    await foreach (var row in result.GetRowsAsync())
                    { if (row.GetInt32(0) != 3989 - count || row.GetInt32(1) != count + 10) { throw new InvalidOperationException("spilled ORDER BY changed a row"); } count++; }
                    Check("spilled ORDER BY repeatable rows", count, 2500);
                }
            }
            Check("spilled ORDER BY releases files", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length, 0);
            foreach (string sql in new[] { "SELECT id,k FROM t", "WITH d AS (SELECT id,k FROM t) SELECT * FROM d" })
            {
                await using var output = (DatabaseResultSet)await session.ExecuteAsync(sql);
                Check("unordered output has files", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length > 0, true);
                int count = 0; bool ordered = true;
                await foreach (var row in output.GetRowsAsync())
                { ordered &= row.GetInt32(0) == count && row.GetInt32(1) == 3999 - count; count++; }
                Check("unordered output encounter order", ordered, true);
                Check("unordered output count", count, 4000);
            }
            Check("unordered output releases files", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length, 0);
            foreach (string sql in new[] { "SELECT id,COUNT(*) FROM t GROUP BY id", "SELECT DISTINCT id FROM t" })
            {
                await using var hash = (DatabaseResultSet)await session.ExecuteAsync(sql);
                Check("hash spill has files", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length > 0, true);
                for (int pass = 0; pass < 2; pass++)
                {
                    int count = 0; bool ordered = true;
                    await foreach (var row in hash.GetRowsAsync())
                    { ordered &= row.GetInt32(0) == count++; }
                    Check("hash spill first-seen order", ordered, true);
                    Check("hash spill repeatable count", count, 4000);
                }
            }
            Check("hash spill releases files", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length, 0);
            Check("spilled CTAS completion", (await session.ExecuteAsync("CREATE TABLE archive AS SELECT * FROM t ORDER BY id DESC")).AffectedCount, 4000L);
            Check("spilled CTAS physical order", await RowsAsync(session, "SELECT id,k FROM archive LIMIT 3", CancellationToken.None), [[3999, 0], [3998, 1], [3997, 2]]);
            Check("spilled DISTINCT CTAS completion", (await session.ExecuteAsync("CREATE TABLE distinct_archive AS SELECT DISTINCT k%3 AS n FROM t ORDER BY id DESC")).AffectedCount, 3L);
            Check("spilled DISTINCT CTAS representatives", await RowsAsync(session, "SELECT n FROM distinct_archive", CancellationToken.None), [[0L], [1L], [2L]]);
            Check("spilled CTAS releases files", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length, 0);
            Check("unordered CTAS completion", (await session.ExecuteAsync("CREATE TABLE unordered_archive AS SELECT * FROM t")).AffectedCount, 4000L);
            Check("unordered CTAS physical order", await RowsAsync(session, "SELECT id,k FROM unordered_archive LIMIT 3", CancellationToken.None), [[0, 3999], [1, 3998], [2, 3997]]);
            Check("unordered CTAS releases files", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length, 0);
            await using (var deferred = (DatabaseResultSet)await session.ExecuteAsync("SELECT observe_value(id),id FROM t ORDER BY id"))
            {
                Check("deferred ORDER BY spills", Directory.GetFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Length > 0, true);
                int count = 0;
                await foreach (var row in deferred.GetRowsAsync())
                { if (row.GetInt32(1) != count++) { throw new InvalidOperationException("deferred ORDER BY changed a row"); } }
                Check("deferred ORDER BY rows", count, 4000);
            }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    private static Task RunTempSpaceAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "cohesion-temp-aot-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var space = StorageTempSpace.Create(directory, 32 * 1024 * 1024, () => 1024 * 1024))
            {
                using var statement = space.CreateStatement(32 * 1024 * 1024);
                using var sort = StorageTempSorter.Create(statement, 65536, 256);
                byte[] key = new byte[4], value = new byte[128];
                for (int i = 0; i < 7000; i++)
                {
                    BinaryPrimitives.WriteInt32BigEndian(key, i % 91);
                    BinaryPrimitives.WriteInt32LittleEndian(value, i);
                    sort.Append(key, value);
                }
                using var reader = sort.Complete();
                int rows = 0, previousKey = -1, previousId = -1;
                bool ordered = true;
                while (reader.MoveNext())
                {
                    int currentKey = BinaryPrimitives.ReadInt32BigEndian(reader.Key.Span);
                    int id = BinaryPrimitives.ReadInt32LittleEndian(reader.Value.Span);
                    ordered &= currentKey > previousKey || (currentKey == previousKey && id > previousId);
                    previousKey = currentKey; previousId = id; rows++;
                }
                Check("temp external sort rows", rows, 7000);
                Check("temp external sort stable keys", ordered, true);
                Check("temp external sort passes", sort.MergePasses > 1, true);
                using var partitions = StorageTempPartitions.Create(statement, 2, 17408);
                partitions.Append(0, key); partitions.Append(1, value); partitions.Seal();
                Check("temp hash partition", partitions.GetPartition(1)!.RecordCount, 1L);
                using var refused = space.CreateStatement(0);
                using var empty = refused.CreateRun();
                try { empty.Append(key); Fail("temp statement quota", "growth accepted"); }
                catch (StorageTempException failure) { Check("temp statement quota", failure.Code, "CK05002"); }
            }
            Check("temp disposal files", Directory.GetFiles(directory).Length, 0);
        }
        finally { if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); } }
        return Task.CompletedTask;
    }

    private static async Task RunMigrationAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string root = Directory.CreateTempSubdirectory("cohesion-migration-").FullName;
        SqlDatabaseEngineBuilder Builder()
        {
            var sql = SqlDatabaseEngine.CreateBuilder("schema-aot");
            sql.Options.RootPath = root;
            return sql;
        }
        try
        {
            var original = SqlSchema.Create("app", db => db.Schema(schema =>
                schema.Table("items", table => table.Column("Value").IntType().NotNull())));
            var widened = SqlSchema.Create("app", db => db.Schema(schema =>
                schema.Table("items", table => table.Column("Value").BigintType().NotNull())));
            await using (var first = await Builder().AddDatabase(original).BuildAsync(timeout.Token))
            {
                var database = await first.OpenDatabaseAsync("app", timeout.Token);
                await using var session = await database.CreateSessionAsync(timeout.Token);
                await session.ExecuteAsync("INSERT INTO items VALUES(2000)", cancellationToken: timeout.Token);
            }
            await using (var second = await Builder().AddDatabase(widened).BuildAsync(timeout.Token))
            {
                var database = await second.OpenDatabaseAsync("app", timeout.Token);
                await using var session = await database.CreateSessionAsync(timeout.Token);
                Check("schema widening", await RowsAsync(session, "SELECT Value FROM items", timeout.Token), [[2000L]]);
            }
            try
            {
                await using var rejected = await Builder().AddDatabase(original).BuildAsync(timeout.Token);
                Fail("destructive change", "expected a policy refusal");
            }
            catch (SqlSchemaMigrationException failure)
            {
                Check("destructive change", failure.Diagnostics[0].Code, "CS03105");
            }
            await using var verified = await Builder().AddDatabase("app", database =>
            {
                database.Schema(widened);
                database.Provisioning = SqlProvisioningMode.Verify;
            }).BuildAsync(timeout.Token);
            Check("schema verifies", verified.TryGetDatabase("app", out _), true);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>Builds the engine: the functions, the declared database with its CHECK, and a server on the in-memory driver.</summary>
    private static async Task<SqlDatabaseEngine> BuildAsync(InMemoryConnectionListener listener)
    {
        SqlDatabaseEngineBuilder sql = SqlDatabaseEngine.CreateBuilder(engineName);
        sql.Functions
            .Add(SqlScalarFunction.Create("slugify", static (string text) => Slugify(text), SqlFunctionVolatility.Immutable))
            .Add(SqlScalarFunction.Create("scaled", static (long value, decimal factor) => value * factor, SqlFunctionVolatility.Immutable))
            .Add(SqlScalarFunction.Create("in_range", static (long value, long low, long high) => value >= low && value <= high,
                SqlFunctionVolatility.Immutable))
            .Add(SqlScalarFunction.Create("describe", static (string name, long score, bool active, Guid token) =>
                string.Create(CultureInfo.InvariantCulture, $"{name}:{score}:{(active ? "on" : "off")}:{token:N}"), SqlFunctionVolatility.Stable))
            .Add(SqlAggregateFunction.Create<long, long, long>("product",
                static () => 1L, static (long state, long value) => checked(state * value), static (long state) => state))
            .Add(SqlAggregateFunction.Create<List<string>, string, string>("join_names",
                static () => [], static (List<string> names, string name) => { names.Add(name); return names; },
                static (List<string> names) => string.Join(',', names.Order(StringComparer.Ordinal))))
            // Typed and called on NULL input: the delegate receives null for a NULL argument.
            .Add(SqlScalarFunction.Create("or_none", static (string? note) => note ?? "none", SqlFunctionVolatility.Immutable,
                SqlNullBehavior.CalledOnNullInput))
            .Add(new ClampFunction())
            .Add(new IsMissingFunction())
            .Add(new MedianFunction());
        SqlType cents = SqlType.CreateDomain("cents", SqlType.BigInt);
        sql.Types
            .Add(SqlType.CreateDomain("email", SqlType.VarChar(320),
                SqlScalarFunction.Create("is_email", static (string value) => value.Contains('@'), SqlFunctionVolatility.Immutable)))
            .Add(cents)
            .AddCast(SqlCast.Create<string, long>(SqlType.Text, cents,
                static text => (long)(decimal.Parse(text.TrimStart('$'), CultureInfo.InvariantCulture) * 100), SqlCastContext.Explicit))
            .AddCast(SqlCast.Create<long, string>(cents, SqlType.Text,
                static value => "$" + (value / 100m).ToString("0.00", CultureInfo.InvariantCulture), SqlCastContext.Assignment));
        sql.AddDatabase(databaseName, database => database.Schema(schema => schema.Table("customers", table =>
        {
            table.Column("Id").BigintType().NotNull();
            table.Constraint("PK_customers").PrimaryKey("Id");
            table.Column("Name").TextType();
            table.Column("Score").BigintType().NotNull();
            table.Column("Active").BooleanType().NotNull();
            table.Column("Token").UuidType().NotNull();
            table.Column("Note").TextType();
            table.Column("Email").CustomType("email");
            table.Constraint("ck_name").Check("slugify(Name) <> ''");
        })));
        sql.AddServer(options => options.Listener = listener);

        SqlDatabaseEngine engine = await sql.BuildAsync();
        Check("build declared the database", engine.TryGetDatabase(databaseName, out _), true);
        await engine.Servers[0].StartAsync();
        return engine;
    }

    private static async Task RunInProcessAsync(SqlDatabaseEngine engine)
    {
        engine.TryGetDatabase(databaseName, out SqlDatabase? database);
        await using SqlDatabaseSession session = await database!.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE fk_native(id INT PRIMARY KEY, pid INT, CONSTRAINT fk_cycle FOREIGN KEY(pid) REFERENCES fk_native(id) DEFERRABLE INITIALLY DEFERRED)");
        foreach (var command in new[] { "BEGIN", "INSERT INTO fk_native VALUES(1,2)", "INSERT INTO fk_native VALUES(2,1)", "COMMIT",
            "BEGIN", "INSERT INTO fk_native VALUES(3,4)" })
        { await session.ExecuteAsync(command); }
        CheckFailure("deferred foreign key at commit", await FailureAsync(() => session.ExecuteAsync("COMMIT").AsTask()), "CS03039");
        Check("deferred cycle and rollback", await RowsAsync(session, "SELECT id FROM fk_native ORDER BY id"), [[1], [2]]);
        await session.ExecuteAsync("DROP TABLE fk_native");
        await session.ExecuteAsync("CREATE TABLE copy_native(id INT, flag BOOLEAN)");
        await session.ExecuteAsync("INSERT INTO copy_native VALUES(1,TRUE),(2,NULL)");
        using var copyText = new MemoryStream();
        Check("in process: COPY row count", await session.CopyToAsync("COPY copy_native TO STDOUT", copyText), 2L);
        Check("in process: COPY text escaping and cast", Encoding.UTF8.GetString(copyText.ToArray()), "1\tTRUE\n2\t\\N\n");
        await session.ExecuteAsync("CREATE TABLE savepoint_native(id INT PRIMARY KEY)");
        foreach (string command in new[] { "BEGIN", "SAVEPOINT parent", "SAVEPOINT duplicate", "INSERT INTO savepoint_native VALUES(1)", "SAVEPOINT duplicate", "INSERT INTO savepoint_native VALUES(2)", "ROLLBACK TO duplicate", "RELEASE duplicate", "ROLLBACK TO duplicate", "INSERT INTO savepoint_native VALUES(3)", "RELEASE parent", "COMMIT" })
        { await session.ExecuteAsync(command); }
        Check("in process: named savepoint duplicate/release/undo/commit", await RowsAsync(session, "SELECT id FROM savepoint_native"), [[3]]);
        await session.ExecuteAsync("DROP TABLE savepoint_native");
        await session.ExecuteAsync("CREATE SCHEMA native_namespace", cancellationToken: CancellationToken.None);
        Check("in process: CREATE SCHEMA and SCHEMATA", await RowsAsync(session,
            "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = 'native_namespace'"), [["native_namespace"]]);
        await session.ExecuteAsync("CREATE TABLE native_namespace.t(id INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO native_namespace.t DEFAULT VALUES", cancellationToken: CancellationToken.None);
        CheckFailure("in process: DROP SCHEMA RESTRICT", await FailureAsync(() => session.ExecuteAsync(
            "DROP SCHEMA native_namespace", cancellationToken: CancellationToken.None).AsTask()), "CS03030");
        await session.ExecuteAsync("DROP SCHEMA native_namespace CASCADE", cancellationToken: CancellationToken.None);
        Check("in process: DROP SCHEMA CASCADE", await RowsAsync(session,
            "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = 'native_namespace'"), []);
        await session.ExecuteAsync(
            "INSERT INTO customers (Id, Name, Score, Active, Token, Note, Email) VALUES " +
            "(1, 'Ada Lovelace', 100, TRUE, @first, NULL, 'ada@example.com'), (2, 'Grace Hopper', 200, FALSE, @second, 'admiral', 'grace@example.com')",
            new Dictionary<string, object?> { ["first"] = Token(1), ["second"] = Token(2) },
            CancellationToken.None);

        await session.ExecuteAsync("CREATE FUNCTION sql_increment(p INT) RETURNS INT IMMUTABLE RETURN p + 1");
        await session.ExecuteAsync("CREATE DOMAIN sql_positive AS INT CHECK (VALUE > 0)");
        await session.ExecuteAsync("CREATE TABLE sql_defined (n sql_positive DEFAULT sql_increment(2))");
        await session.ExecuteAsync("INSERT INTO sql_defined VALUES (sql_increment(3))");
        await session.ExecuteAsync("CREATE VIEW native_view AS SELECT sql_increment(n) AS n FROM sql_defined");
        Check("in process: ranking and navigation window stage", await RowsAsync(session,
            "SELECT Id,RANK() OVER w,LAG(Score,1,0) OVER w FROM customers WINDOW w AS(ORDER BY Id) ORDER BY Id"),
            [[1L,1L,0L],[2L,2L,100L]]);
        Check("in process: ROWS frames, aggregate FILTER and value functions", await RowsAsync(session,
            "SELECT Id,SUM(Score) FILTER(WHERE Score>0) OVER w,FIRST_VALUE(Score) OVER w,LAST_VALUE(Score) OVER w,NTH_VALUE(Score,2) OVER w FROM customers WINDOW w AS(ORDER BY Id ROWS UNBOUNDED PRECEDING) ORDER BY Id"),
            [[1L,100m,100L,100L,null],[2L,300m,100L,200L,200L]]);
        Check("in process: RANGE distances, GROUPS and exclusion", await RowsAsync(session,
            "SELECT Id,SUM(Score) OVER(ORDER BY Id RANGE 1 PRECEDING EXCLUDE CURRENT ROW),AVG(Score) OVER(ORDER BY Id GROUPS 1 PRECEDING EXCLUDE TIES),LEAD(Score) IGNORE NULLS OVER(ORDER BY Id) FROM customers ORDER BY Id"),
            [[1L,null,100m,200L],[2L,100m,150m,null]]);
        Check("in process: ordered native and application frame aggregates", await RowsAsync(session,
            "SELECT Id,SUM(Score ORDER BY Id DESC) FILTER(WHERE Score>0) OVER w,product(Score) OVER w FROM customers WINDOW w AS(ORDER BY Id ROWS UNBOUNDED PRECEDING) ORDER BY Id"),
            [[1L,100m,100L],[2L,300m,20000L]]);
        Check("in process: persisted view with pinned call", await RowsAsync(session, "SELECT n FROM native_view"), [[5]]);
        Check("in process: VIEWS metadata", await RowsAsync(session, "SELECT CHECK_OPTION, IS_UPDATABLE FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME = 'native_view'"), [["NONE", "NO"]]);
        await session.ExecuteAsync("CREATE TABLE array_native (items INT[] PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO array_native VALUES (@items)",
            new Dictionary<string, object?> { ["items"] = new int?[] { 1, null, 3 } });
        var arrayRows = await RowsAsync(session, "SELECT items FROM array_native WHERE items = ARRAY[1,NULL,3]");
        Check("in process array storage and lookup", arrayRows[0][0] is int?[] items && items.SequenceEqual(new int?[] { 1, null, 3 }), true);
        await session.ExecuteAsync("CREATE TABLE fixed_codes (c CHAR(3) PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO fixed_codes VALUES ('a')");
        await session.ExecuteAsync("CREATE TABLE type_aliases (n NCHAR(3), s NVARCHAR(MAX), f DOUBLE PRECISION, d TIMESTAMP WITH TIME ZONE)");
        await session.ExecuteAsync("INSERT INTO type_aliases (n, s, f) VALUES ('ab', 'text', 1.5)");
        await session.ExecuteAsync("CREATE SEQUENCE native_sequence AS SMALLINT START 10 INCREMENT 2");
        Check("in process: sequence row sharing and nextval", await RowsAsync(session,
            "SELECT NEXT VALUE FOR native_sequence, NEXT VALUE FOR native_sequence, nextval('native_sequence')"), [[10L, 10L, 12L]]);
        await session.ExecuteAsync("ALTER SEQUENCE native_sequence RESTART WITH 20");
        Check("in process: sequence setval and session state", await RowsAsync(session,
            "SELECT setval('native_sequence', 30, false), nextval('native_sequence'::regclass), currval('native_sequence'), lastval()"), [[30L, 30L, 30L, 30L]]);
        Check("in process: sequence metadata", await RowsAsync(session,
            "SELECT DATA_TYPE, START_VALUE FROM INFORMATION_SCHEMA.SEQUENCES WHERE SEQUENCE_NAME='native_sequence'"), [["SMALLINT", "10"]]);
        await session.ExecuteAsync("DROP SEQUENCE native_sequence RESTRICT");
        await session.ExecuteAsync("CREATE TABLE serial_review(id SERIAL)");
        await session.ExecuteAsync("ALTER TABLE serial_review ALTER id RESTART WITH 100");
        await session.ExecuteAsync("ALTER TABLE serial_review ALTER id TYPE BIGINT");
        await session.ExecuteAsync("INSERT INTO serial_review OVERRIDING USER VALUE VALUES(999)");
        await session.ExecuteAsync("INSERT INTO serial_review OVERRIDING USER VALUE SELECT 998");
        Check("in process: serial restart, type change and overriding plans", await RowsAsync(session,
            "SELECT id FROM serial_review ORDER BY id"), [[100L], [101L]]);
        CheckFailure("in process: ignored identity input still checks assignment", await FailureAsync(async () =>
            await session.ExecuteAsync("INSERT INTO serial_review OVERRIDING USER VALUE SELECT DATE '2026-01-01'")), "CS05013");
        await session.ExecuteAsync("CREATE TABLE tiny_review(id TINYINT GENERATED BY DEFAULT AS IDENTITY)");
        Check("in process: identity sequence precision", await RowsAsync(session,
            "SELECT NUMERIC_PRECISION FROM INFORMATION_SCHEMA.SEQUENCES WHERE SEQUENCE_NAME='tiny_review_id_seq'"), [[8L]]);
        await session.ExecuteAsync("CREATE TABLE exhausted_review(id SMALLSERIAL)");
        await session.ExecuteAsync("ALTER TABLE exhausted_review ALTER id RESTART WITH 32767");
        await session.ExecuteAsync("INSERT INTO exhausted_review DEFAULT VALUES");
        CheckFailure("in process: identity exhaustion diagnostic", await FailureAsync(async () =>
            await session.ExecuteAsync("INSERT INTO exhausted_review DEFAULT VALUES")), "CS02002");
        await session.ExecuteAsync("CREATE TABLE partial_guard(k INT,active BOOLEAN)");
        await session.ExecuteAsync("INSERT INTO partial_guard VALUES(7,TRUE),(7,FALSE),(NULL,TRUE),(NULL,TRUE)");
        await session.ExecuteAsync("CREATE UNIQUE INDEX partial_uq ON partial_guard(k DESC NULLS LAST) WHERE active");
        CheckFailure("in process: partial uniqueness entering predicate", await FailureAsync(() => session.ExecuteAsync(
            "UPDATE partial_guard SET active=TRUE WHERE active=FALSE").AsTask()), "CS03037");
        await session.ExecuteAsync("UPDATE partial_guard SET active=FALSE WHERE k=7 AND active");
        await session.ExecuteAsync("INSERT INTO partial_guard VALUES(7,TRUE)");
        Check("in process: partial index canonical metadata", await RowsAsync(session,
            "SELECT PREDICATE FROM COHESION_SCHEMA.INDEXES WHERE INDEX_NAME='partial_uq'"), [["active"]]);
        Check("in process: partial index never supplies an incomplete query", await RowsAsync(session,
            "SELECT COUNT(*) FROM partial_guard WHERE k=7"), [[3L]]);
        await session.ExecuteAsync("CREATE TABLE directed_guard(id INT,a INT,b INT)");
        await session.ExecuteAsync("INSERT INTO directed_guard VALUES(1,1,2),(2,1,3),(3,1,NULL),(4,2,3)");
        await session.ExecuteAsync("CREATE INDEX directed_ix ON directed_guard(a DESC NULLS LAST,b ASC NULLS FIRST)");
        Check("in process: directed equality-prefix range", await RowsAsync(session,
            "SELECT id FROM directed_guard WHERE a=1 AND b>=2 AND b<=3 ORDER BY b DESC"), [[2], [1]]);
        Check("in process: directed canonical metadata", await RowsAsync(session,
            "SELECT DIRECTION,NULL_PLACEMENT FROM COHESION_SCHEMA.INDEXES WHERE INDEX_NAME='directed_ix' ORDER BY ORDINAL_POSITION"),
            [["DESC", null], [null, null]]);
        await session.ExecuteAsync("INSERT INTO partial_guard VALUES(7,TRUE) ON CONFLICT(k) WHERE active=TRUE DO UPDATE SET active=FALSE");
        Check("in process: partial inference applies replacement membership", await RowsAsync(session,
            "SELECT COUNT(*) FROM partial_guard WHERE k=7 AND active"), [[0L]]);
        var partialProof = await RowsAsync(session, "EXPLAIN SELECT k FROM partial_guard WHERE k=7 AND active");
        Check("in process: partial index EXPLAIN proof", [[partialProof.Any(row =>
            Equals(row[4], "partial_uq") && row[5]!.ToString()!.Contains("implied_by=", StringComparison.Ordinal))]], [[true]]);
        await session.ExecuteAsync("CREATE TABLE identity_guard (id BIGINT GENERATED BY DEFAULT AS IDENTITY (START WITH 100 INCREMENT BY 5), label INT)");
        await session.ExecuteAsync("INSERT INTO identity_guard (label) VALUES (1), (2)");
        await session.ExecuteAsync("UPDATE identity_guard SET id = DEFAULT WHERE label = 1");
        await session.ExecuteAsync("CREATE TABLE returning_native (id INT GENERATED ALWAYS AS IDENTITY, value INT DEFAULT (1 + 2))");
        await using (var written = (DatabaseResultSet)await session.ExecuteAsync("INSERT INTO returning_native DEFAULT VALUES RETURNING *"))
        {
            Check("in process: RETURNING stored defaults and identity", await RowsFromResultAsync(written), [[1, 3]]);
            Check("in process: RETURNING affected count", written.AffectedCount, 1L);
        }
        Check("in process: UPDATE RETURNING", await RowsAsync(session, "UPDATE returning_native SET value = value + 1 RETURNING value"), [[4]]);
        await session.ExecuteAsync("CREATE TABLE joined_native (id INT PRIMARY KEY,value INT)");
        await session.ExecuteAsync("INSERT INTO joined_native VALUES(1,4)");
        await session.ExecuteAsync("CREATE TABLE source_native (id INT,v INT)");
        await session.ExecuteAsync("INSERT INTO source_native VALUES(1,8)");
        Check("in process: UPDATE FROM", await RowsAsync(session, "UPDATE joined_native SET value=s.v FROM source_native AS s WHERE joined_native.id=s.id RETURNING joined_native.value,s.v"), [[8,8]]);
        await session.ExecuteAsync("INSERT INTO source_native VALUES(1,8)");
        CheckFailure("in process: UPDATE FROM cardinality", await FailureAsync(() => RowsAsync(session, "UPDATE joined_native SET value=s.v FROM source_native AS s WHERE joined_native.id=s.id")), "CS05068");
        Check("in process: DELETE USING deduplication", await RowsAsync(session, "DELETE FROM joined_native USING source_native AS s WHERE joined_native.id=s.id RETURNING joined_native.value,s.v"), [[8,8]]);
        await session.ExecuteAsync("CREATE TABLE upsert_native (id INT PRIMARY KEY, value INT DEFAULT (1 + 2))");
        await session.ExecuteAsync("INSERT INTO upsert_native VALUES (1, 10)");
        Check("in process: ON CONFLICT EXCLUDED RETURNING", await RowsAsync(session,
            "INSERT INTO upsert_native (id) VALUES (1), (2) ON CONFLICT (id) DO UPDATE SET value = upsert_native.value + EXCLUDED.value RETURNING id, value"), [[1, 13], [2, 3]]);
        await session.ExecuteAsync("CREATE TABLE upsert_self_native (id INT PRIMARY KEY, parent INT REFERENCES upsert_self_native(id))");
        await session.ExecuteAsync("INSERT INTO upsert_self_native VALUES (1, 1)");
        Check("in process: ON CONFLICT pending self-reference", await RowsAsync(session,
            "INSERT INTO upsert_self_native VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET id = 10, parent = 10 RETURNING id, parent"), [[10, 10]]);
        Check("in process: IDENTITY and UPDATE DEFAULT", await RowsAsync(session, "SELECT id FROM identity_guard ORDER BY id"), [[105L], [110L]]);
        await session.ExecuteAsync("CREATE TABLE null_ordering (id INT, x INT, name TEXT)");
        await session.ExecuteAsync("INSERT INTO null_ordering VALUES (2, NULL, 'b'), (1, 1, 'a'), (3, 2, 'c')");
        Check("in process: NULLS LAST", await RowsAsync(session, "SELECT id FROM null_ordering ORDER BY x NULLS LAST, id"), [[1], [3], [2]]);
        Check("in process: DESC NULLS FIRST", await RowsAsync(session, "SELECT id FROM null_ordering ORDER BY x DESC NULLS FIRST, id"), [[2], [3], [1]]);
        Check("in process: DISTINCT ON keeps the highest id per group", await RowsAsync(session,
            "SELECT DISTINCT ON (id % 2) id FROM null_ordering ORDER BY id % 2,id DESC"), [[2], [3]]);
        Check("in process: aggregate NULL placement", await RowsAsync(session, "SELECT STRING_AGG(name, ',' ORDER BY x NULLS LAST, id) FROM null_ordering"), [["a,c,b"]]);
        Check("in process: SELECT without FROM (#1373)", await RowsAsync(session, "SELECT (SELECT 42) WHERE 1 IN (SELECT 1) AND EXISTS (SELECT NULL)"), [[42L]]);
        Check("in process: recursive LIMIT demand (#1719)", await RowsAsync(session,
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) SELECT n FROM r LIMIT 3"), [[1L], [2L], [3L]]);
        Check("in process: recursive DISTINCT fixpoint (#1719)", await RowsAsync(session,
            "WITH RECURSIVE r(n) AS (SELECT NULL UNION SELECT n FROM r) SELECT n FROM r"), [[null]]);
        Check("in process: public function timestamp (#1373)",
            new SqlFunctionContext(default, null, CancellationToken.None, DateTimeOffset.UnixEpoch).TransactionTimestamp, DateTimeOffset.UnixEpoch);
        Check<DateTimeOffset?>("in process: absent function timestamp (#1373)", default(SqlFunctionContext).TransactionTimestamp, null);
        CheckFailure("in process: non-Boolean WHERE (#1190)", await FailureAsync(() => RowsAsync(session, "SELECT 1 WHERE 1")), "CS02003");
        CheckFailure("in process: mixed Boolean alternatives (#1788)", await FailureAsync(() => RowsAsync(session, "SELECT 1 WHERE COALESCE(TRUE, 1)")), "CS02080");
        Check("in process: common alternative conversions (#1788)", await RowsAsync(session,
            "SELECT CASE WHEN FALSE THEN 1 ELSE 2.5 END, COALESCE(NULL::INT, '3'), COALESCE(CASE WHEN TRUE THEN 16777217 ELSE NULL::REAL END, 0::DOUBLE PRECISION)"), [[2.5m, 3, 16777216d]]);
        CheckFailure("in process: skipped unknown alternative (#1788)", await FailureAsync(() => RowsAsync(session, "SELECT COALESCE(1, 'x')")), "CS02022");
        Check("in process: Boolean string literal (#1190)", await RowsAsync(session, "SELECT 1 WHERE 'YeS'"), [[1L]]);
        Check("in process: Boolean UNKNOWN (#1190)", await RowsAsync(session, "SELECT NULL AND TRUE, NULL OR FALSE, CASE WHEN NULL THEN 1 END"), [[null, null, null]]);
        Check("in process: FROM-less aggregate (#1373)", await RowsAsync(session, "SELECT COUNT(*) WHERE FALSE"), [[0L]]);
        Check("in process: OFFSET FETCH", await RowsAsync(session, "SELECT Id FROM customers ORDER BY Id OFFSET 1 ROW FETCH FIRST ROW ONLY"), [[2L]]);
        Check("in process: OFFSET before LIMIT", await RowsAsync(session, "SELECT Id FROM customers ORDER BY Id OFFSET 1 LIMIT 1"), [[2L]]);
        Check("in process: TOP after sorting", await RowsAsync(session, "SELECT TOP (1) Id FROM customers ORDER BY Id DESC"), [[2L]]);
        Check("in process: all CAST families", await RowsAsync(session, allCasts), _allCasts);
        Check("in process: JSON access and scalar conversions", await RowsAsync(session, jsonAccess), _jsonAccess);
        Check("in process: SQL/JSON path clauses and coercions", await RowsAsync(session, jsonPaths), _jsonPaths);
        Check("in process: distinct truth tests and ESCAPE", await RowsAsync(session, predicates), _predicates);
        Check("in process: integer bitwise types and precedence", await RowsAsync(session, bitwise), _bitwise);
        Check("in process: regex built from each row", await RowsAsync(session,
            "SELECT Name ~ ('^' || SUBSTRING(Name, 1, 1) || '.*$') FROM customers ORDER BY Id"), [[true], [true]]);
        Check("in process: scalar regex functions and captures", await RowsAsync(session,
            "SELECT REGEXP_LIKE(Name, 'a', 'i'), REGEXP_COUNT(Name, '.'), REGEXP_INSTR('😀' || Name, '(.+)', 2, 1, 0, '', 1), " +
            "REGEXP_SUBSTR(Name, '(.)', 1, 1, '', 1), REGEXP_REPLACE('😀' || Name, '^(.).+', '<\\1>') " +
            "FROM customers WHERE Id = 1"), [[true, 12, 2, "A", "<😀>"]]);
        Check("in process: ordinary folded LIKE anchors", await RowsAsync(session,
            "SELECT RPAD('a', 200000, 'a') COLLATE case_insensitive LIKE '%a', " +
            "(RPAD('z', 199997, 'z') || 'abc') COLLATE case_insensitive LIKE '%abc%', " +
            "(RPAD('a', 199988, 'a') || '@example.com') COLLATE case_insensitive LIKE '%@example.com', " +
            "('abc' || RPAD('z', 199997, 'z')) COLLATE case_insensitive LIKE 'abc%', " +
            "RPAD('a', 200000, 'a') COLLATE case_insensitive LIKE 'abc%', " +
            "RPAD('a', 200000, 'a') COLLATE case_insensitive NOT LIKE '%b' FROM customers WHERE Id = 1"), [[true, true, true, true, false, true]]);
        CheckFailure("in process: invalid ESCAPE", await FailureAsync(() => RowsAsync(session,
            "SELECT Name LIKE 'x!' ESCAPE '!' FROM customers")), "CS02034");
        Check("in process: RIGHT normalization", await RowsAsync(session, rightJoin), [[1L, 1L], [null, 2L]]);
        Check("in process: FULL coalesces both unmatched sides", await RowsAsync(session, fullJoin), [[1L, 1L, null], [2L, 2L, null], [3L, null, 3L]]);
        Check("in process: FULL merged grouping keys", await RowsAsync(session, fullGroup), [[1L, 1L], [2L, 1L], [3L, 1L]]);
        Check("in process: three-way USING and LEFT", await RowsAsync(session, expandedJoin), [[1L, 1L], [2L, null]]);
        Check("in process: comma and CROSS", await RowsAsync(session, crossJoin), [[8L]]);
        await session.ExecuteAsync("CREATE TABLE large_join_input(id BIGINT PRIMARY KEY,k BIGINT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE large_join_seed(id BIGINT PRIMARY KEY,k BIGINT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO large_join_input VALUES(1,1),(2,2),(3,3)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO large_join_seed VALUES(1,1)", cancellationToken: CancellationToken.None);
        Check("in process: large greedy join", await RowsAsync(session, _largeJoin), [[1L, 1L]]);
        Check("in process: greedy EXPLAIN", (await RowsAsync(session, "EXPLAIN " + _largeJoin)).SelectMany(row => row).OfType<string>()
            .Any(detail => detail.Contains("join_search=greedy_connected", StringComparison.Ordinal)), true);
        Check("in process: set operations", await RowsAsync(session, setOperations), [[2L]]);
        Check("in process: set subquery", await RowsAsync(session, "SELECT Id FROM customers WHERE Id IN (SELECT Id FROM customers EXCEPT SELECT Id FROM customers WHERE Id = 1)"), [[2L]]);
        Check("in process: quantified comparisons", await RowsAsync(session, "SELECT 1 = ANY (SELECT 1 UNION ALL SELECT NULL), NULL <> SOME (SELECT 1 WHERE FALSE), NULL < ALL (SELECT 1 WHERE FALSE), 1 > ALL (SELECT NULL)"), [[true, false, true, null]]);
        Check("in process: LEFT JOIN LATERAL", await RowsAsync(session, lateralJoin), [[1L, 1L], [2L, null]]);
        Check("in process: renamed derived join", await RowsAsync(session, derivedJoin), [[1L]]);
        Check("in process: correlated scalar EXISTS and IN", await RowsAsync(session, correlatedRows), [[1L, 100L], [2L, 200L]]);
        CheckFailure("in process: correlated cardinality", await FailureAsync(() => RowsAsync(session, correlatedCardinality)), "one row");
        await session.ExecuteAsync("CREATE TABLE subquery_guard (id INT)");
        await session.ExecuteAsync("INSERT INTO subquery_guard VALUES (1), (2)");
        var subqueryUpdate = await session.ExecuteAsync("UPDATE subquery_guard SET id = id + 10 WHERE EXISTS (SELECT u.id FROM subquery_guard u WHERE u.id = subquery_guard.id AND u.id = 1)");
        Check("in process: UPDATE WHERE subquery", subqueryUpdate.AffectedCount, 1L);
        var subqueryDelete = await session.ExecuteAsync("DELETE FROM subquery_guard WHERE id > (SELECT AVG(id) FROM subquery_guard)");
        Check("in process: DELETE WHERE snapshot", subqueryDelete.AffectedCount, 1L);
        Check("in process: DML subquery rows", await RowsAsync(session, "SELECT id FROM subquery_guard"), [[2]]);
        await session.ExecuteAsync("CREATE TABLE alter_guard (id INT PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO alter_guard VALUES (1)");
        await session.ExecuteAsync("ALTER TABLE alter_guard ADD v INT NOT NULL DEFAULT 7");
        await session.ExecuteAsync("ALTER TABLE alter_guard ALTER v SET DEFAULT -9");
        await session.ExecuteAsync("INSERT INTO alter_guard(id) VALUES (2)");
        await session.ExecuteAsync("ALTER TABLE alter_guard RENAME v TO value");
        await session.ExecuteAsync("ALTER TABLE alter_guard RENAME TO altered_guard");
        await session.ExecuteAsync("ALTER TABLE altered_guard ALTER value DROP DEFAULT");
        await session.ExecuteAsync("ALTER TABLE altered_guard ALTER value DROP NOT NULL");
        await session.ExecuteAsync("ALTER TABLE altered_guard ALTER value SET NOT NULL");
        Check("in process: ALTER rename and frozen missing values", await RowsAsync(session, "SELECT value FROM altered_guard ORDER BY id"), [[7], [-9]]);
        await session.ExecuteAsync("ALTER TABLE altered_guard ADD gone INT", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("ALTER TABLE altered_guard DROP COLUMN gone", cancellationToken: CancellationToken.None);
        await database.RewriteTableAsync("dbo", "altered_guard", CancellationToken.None);
        Check("in process: rewritten rows and index seek", await RowsAsync(session, "SELECT value FROM altered_guard WHERE id=1"), [[7]]);
        Check("in process: rewritten index plan", (await RowsAsync(session, "EXPLAIN SELECT value FROM altered_guard WHERE id=1"))
            .Any(row => Equals(row[2], "IndexSeek")), true);
        await session.ExecuteAsync("ALTER TABLE altered_guard ALTER value TYPE BIGINT USING value+id", cancellationToken: CancellationToken.None);
        Check("in process: ALTER TYPE USING", await RowsAsync(session, "SELECT value FROM altered_guard ORDER BY id"), [[8L], [-7L]]);
        await session.ExecuteAsync("CREATE TABLE large_guard(id INT PRIMARY KEY, value TEXT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO large_guard VALUES(1, @value)", new Dictionary<string, object?> { ["value"] = _largeText }, CancellationToken.None);
        await session.ExecuteAsync("UPDATE large_guard SET id = id + 1", cancellationToken: CancellationToken.None);
        Check("in process: a value stored outside its row", await RowsAsync(session, "SELECT id, value FROM large_guard"), [[2, _largeText]]);
        await session.ExecuteAsync("CREATE TABLE aggregate_guard (id INT, g INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO aggregate_guard VALUES (2, 1), (1, 1), (2, 1)", cancellationToken: CancellationToken.None);
        foreach (string grouping in new[] { "", " GROUP BY g" })
        {
            Check("in process: DISTINCT, ALL and ordered aggregates" + grouping, await RowsAsync(session,
                "SELECT COUNT(DISTINCT id), COUNT(ALL id), SUM(DISTINCT id), SUM(ALL id), STRING_AGG(CAST(id AS TEXT), ',' ORDER BY id DESC), LISTAGG(DISTINCT CAST(id AS TEXT)) WITHIN GROUP (ORDER BY CAST(id AS TEXT)) FROM aggregate_guard" + grouping), [[2L, 3L, 3m, 5m, "2,2,1", "12"]]);
            Check("in process: single string aggregate" + grouping, await RowsAsync(session,
                "SELECT STRING_AGG(CAST(id AS TEXT), ',') FROM aggregate_guard WHERE id = 1" + grouping), [["1"]]);
        }
        Check("in process: T1 scalars and transaction clock", await RowsAsync(session, t1Scalars), _t1Scalars);
        await session.ExecuteAsync("CREATE TABLE action_parent (id INT PRIMARY KEY)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE action_child (pid INT DEFAULT (1 + 1) REFERENCES action_parent(id) ON DELETE SET DEFAULT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE null_child (pid INT REFERENCES action_parent(id) ON DELETE SET NULL)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO action_parent VALUES (1), (2)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO action_child VALUES (1)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO null_child VALUES (1)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("DELETE FROM action_parent WHERE id = 1", cancellationToken: CancellationToken.None);
        Check("in process: SET DEFAULT expression", await RowsAsync(session, "SELECT pid FROM action_child"), [[2]]);
        Check("in process: SET NULL", await RowsAsync(session, "SELECT pid FROM null_child"), [[null]]);
        await session.ExecuteAsync("CREATE TABLE update_parent (id INT PRIMARY KEY)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO update_parent VALUES (1)", cancellationToken: CancellationToken.None);
        string[] updateActions = ["CASCADE", "SET NULL", "SET DEFAULT", "RESTRICT", "NO ACTION"];
        for (int actionIndex = 0; actionIndex < updateActions.Length; actionIndex++)
        {
            string action = updateActions[actionIndex];
            string declaration = $"CREATE TABLE update_child_{actionIndex} (pid INT, CONSTRAINT update_fk_{actionIndex} FOREIGN KEY(pid) REFERENCES update_parent(id) ON UPDATE {action} ON DELETE CASCADE)";
            var parsedConstraint = ((SqlCreateTableExpression)((SqlQueryStatement)new SqlQueryParser().Parse(declaration + ";")).SqlExpression).Constraints.Single();
            Check("in process: ON UPDATE rendering " + action,
                SqlExpressionRenderer.Render(parsedConstraint).Contains(" ON DELETE CASCADE ON UPDATE " + action, StringComparison.Ordinal), true);
            await session.ExecuteAsync(declaration, cancellationToken: CancellationToken.None);
            Check("in process: ON UPDATE metadata " + action, await RowsAsync(session,
                $"SELECT UPDATE_RULE FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_NAME='update_fk_{actionIndex}'"), [[action]]);
            if (actionIndex < 3)
            {
                await session.ExecuteAsync($"INSERT INTO update_child_{actionIndex} VALUES(1)", cancellationToken:CancellationToken.None);
                await session.ExecuteAsync("UPDATE update_parent SET id=2", cancellationToken:CancellationToken.None);
                Check("in process: ON UPDATE action " + action, await RowsAsync(session,$"SELECT pid FROM update_child_{actionIndex}"), action == "CASCADE" ? [[2]] : [[null]]);
                await session.ExecuteAsync("UPDATE update_parent SET id=1", cancellationToken:CancellationToken.None);
            }
            await session.ExecuteAsync($"DROP TABLE update_child_{actionIndex}", cancellationToken: CancellationToken.None);
        }
        await session.ExecuteAsync("CREATE TABLE update_self (id INT PRIMARY KEY, pid INT REFERENCES update_self(id) ON UPDATE CASCADE)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO update_self VALUES (1,1)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("UPDATE update_self SET id=2", cancellationToken:CancellationToken.None);
        Check("in process: self ON UPDATE action", await RowsAsync(session,"SELECT id,pid FROM update_self"), [[2,2]]);
        await session.ExecuteAsync("CREATE TABLE expression_clock (id INT DEFAULT CAST('3' AS INT), stamp TIMESTAMP DEFAULT CURRENT_TIMESTAMP)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("BEGIN", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO expression_clock DEFAULT VALUES", cancellationToken: CancellationToken.None);
        Check("in process: expression DEFAULT transaction clock", await RowsAsync(session,
            "SELECT id, stamp = CAST(CURRENT_TIMESTAMP AS TIMESTAMP) FROM expression_clock"), [[3, true]]);
        await session.ExecuteAsync("COMMIT", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE temporal_text_guard (t TIME DEFAULT '1 PM', i INTERVAL DEFAULT '-922337203685.4775808 seconds', f DOUBLE)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO temporal_text_guard DEFAULT VALUES", cancellationToken: CancellationToken.None);
        Check("in process: temporal text defaults preserve ticks", await RowsAsync(session,
            "SELECT t, i FROM temporal_text_guard"), [[new TimeOnly(13, 0), TimeSpan.MinValue]]);
        Check("in process: PostgreSQL TIME and INTERVAL forms", await RowsAsync(session,
            "SELECT CAST('1:02' AS TIME), CAST('13:45:00.' AS TIME), CAST('10:00Z' AS TIME), CAST('1 2 hours' AS INTERVAL), CAST('@ 1 day 2 hours ago' AS INTERVAL)"),
            [[new TimeOnly(1, 2), new TimeOnly(13, 45), new TimeOnly(10, 0), TimeSpan.FromHours(26), TimeSpan.FromHours(-26)]]);
        CheckFailure("in process: temporal assignment diagnostics", await FailureAsync(async () =>
            await session.ExecuteAsync("INSERT INTO temporal_text_guard(t) VALUES ('25:00')", cancellationToken: CancellationToken.None)), "CS02048");
        CheckFailure("in process: floating assignment grouping", await FailureAsync(async () =>
            await session.ExecuteAsync("INSERT INTO temporal_text_guard(f) VALUES ('1,000')", cancellationToken: CancellationToken.None)), "CS02022");
        CheckFailure("in process: floating assignment overflow", await FailureAsync(async () =>
            await session.ExecuteAsync("INSERT INTO temporal_text_guard(f) VALUES ('1e400')", cancellationToken: CancellationToken.None)), "CS02002");
        Check("in process: strict typed literals", await RowsAsync(session, typedLiterals), _typedLiterals);
        Check("in process: ISO type names and SQL Server lexical aliases", await RowsAsync(session, typeAliases), _typeAliases);
        Check("in process: CHAR storage, cast, length, concat, LIKE and seek", await RowsAsync(session, characters), _characters);
        await session.ExecuteAsync("CREATE TABLE default_guard (id INT DEFAULT 7 NOT NULL, label TEXT DEFAULT 'seed', note INT)");
        await session.ExecuteAsync("INSERT INTO default_guard (label, id) VALUES (DEFAULT, 1), (NULL, 2)");
        await session.ExecuteAsync("INSERT INTO default_guard DEFAULT VALUES");
        await session.ExecuteAsync("UPDATE default_guard SET label = DEFAULT, note = DEFAULT WHERE id = 2");
        Check("in process: DEFAULT items, DEFAULT VALUES and UPDATE DEFAULT",
            await RowsAsync(session, "SELECT id, label, note FROM default_guard ORDER BY id"),
            [[1, "seed", null], [2, "seed", null], [7, "seed", null]]);
        Check("in process: SQL function and domain", await RowsAsync(session, "SELECT sql_increment(n) FROM sql_defined"), [[5]]);
        var explained = await RowsAsync(session, "EXPLAIN SELECT c FROM fixed_codes WHERE c = 'a'");
        Check("in process: EXPLAIN retains index and shared columns", explained.Any(row => Equals(row[2], "IndexOnlyScan") && row[4] is string && row.Length == 8), true);
        await RowsAsync(session, "EXPLAIN DELETE FROM default_guard");
        Check("in process: EXPLAIN DELETE has no effects", await RowsAsync(session, "SELECT COUNT(*) FROM default_guard"), [[3L]]);
        var mergePlan = await RowsAsync(session, "EXPLAIN " + mergeBinding);
        Check("in process: MERGE binding and ordered actions", mergePlan.Any(row => Equals(row[2], "Merge")) &&
            mergePlan.Count(row => Equals(row[2], "MergeAction")) == 3, true);
        var merged = await RowsAsync(session, mergeBinding);
        Check("in process: MERGE actions execute", merged.Length == 3 && merged.All(row => Equals(row[0], "UPDATE")), true);
        Check("in process: MERGE retains target count", await RowsAsync(session, "SELECT COUNT(*) FROM default_guard"), [[3L]]);
        foreach (string side in new[] { "left", "right" })
        {
            await session.ExecuteAsync($"CREATE TABLE hash_{side}(id INT PRIMARY KEY,k INT)");
            await session.ExecuteAsync($"INSERT INTO hash_{side} VALUES " + string.Join(',', Enumerable.Range(1, 80).Select(id => $"({id},{id})")));
        }
        const string hashQuery = "SELECT l.id,r.id FROM hash_left l JOIN hash_right r ON l.k=r.k ORDER BY l.id";
        Check("in process: hash join pairs", await RowsAsync(session, hashQuery),
            Enumerable.Range(1, 80).Select(id => new object?[] { id, id }).ToArray());
        var hashPlan = await RowsAsync(session, "EXPLAIN " + hashQuery);
        Check("in process: plain hash EXPLAIN has no actual counts", hashPlan.Any(row => Equals(row[2], "HashJoin")) && hashPlan.All(row => row[7] is null), true);
        var hashAnalysis = await RowsAsync(session, "EXPLAIN ANALYZE " + hashQuery);
        Check("in process: hash analysis actual candidates", hashAnalysis.Any(row => Equals(row[2], "JoinStep") && Equals(row[7], 80L)), true);
        foreach (string table in new[] { "analysis_outer", "analysis_outer_join", "analysis_inner", "analysis_inner_join" })
        {
            await session.ExecuteAsync($"CREATE TABLE {table}(id INT)");
            await session.ExecuteAsync($"INSERT INTO {table} VALUES (1),(2)");
        }
        foreach (bool joins in new[] { false, true })
        {
            string nestedQuery = joins
                ? "SELECT o.id,(SELECT COUNT(*) FROM analysis_inner i JOIN analysis_inner_join r ON i.id=r.id WHERE i.id<=o.id) AS n FROM analysis_outer o JOIN analysis_outer_join p ON o.id=p.id ORDER BY o.id"
                : "SELECT o.id,(SELECT COUNT(*) FROM analysis_inner i WHERE i.id<=o.id) AS n FROM analysis_outer o ORDER BY o.id";
            var nestedAnalysis = await RowsAsync(session, "EXPLAIN ANALYZE " + nestedQuery);
            Check($"in process: correlated {(joins ? "join" : "select")} analysis excludes child candidates",
                nestedAnalysis.Any(row => Equals(row[1], 0) && Equals(row[2], joins ? "HashJoin" : "Select") && Equals(row[7], 2L)), true);
        }
        await session.ExecuteAsync("CREATE TABLE binary_keys (key_bytes VARBINARY(4))");
        await session.ExecuteAsync("CREATE INDEX by_bytes ON binary_keys (key_bytes)");
        await using (var description = (DatabaseResultSet)await session.ExecuteAsync(
            "EXPLAIN SELECT key_bytes FROM binary_keys WHERE key_bytes = @key",
            new Dictionary<string, object?> { ["key"] = new byte[] { 0, 0xAB, 0xFF } }, CancellationToken.None))
        {
            bool describedBytes = false;
            await foreach (var row in description.GetRowsAsync(CancellationToken.None))
            {
                describedBytes |= row.GetString(2) == "IndexOnlyScan" && row.GetString(5) == "key_bytes = X'00ABFF'";
            }
            Check("in process: EXPLAIN binary bounds", describedBytes, true);
        }
        Check("in process: scalars of every arity, strict and non-strict", await RowsAsync(session, projection), _projection);
        Check("in process: typed and hand-written aggregates", await RowsAsync(session, aggregates), _aggregates);
        Check("in process: grouping sets and subtotal masks", await RowsAsync(session, groupingSets),
            [[false,0,0,1L,200m],[true,0,0,1L,100m],[null,1,1,2L,300m]]);
        Check("in process: correlated grouping masks", await RowsAsync(session, outerGrouping),
            [[false,0,0,1L],[true,0,0,1L],[null,1,1,2L]]);
        Check("in process: FILTER and Boolean/statistical aggregates", await RowsAsync(session, aggregateFilter),
            [[2L, null, true, true, true, 5000m, 5000m, 50m, 2500d, 1d]]);
        Check("in process: COHESION_SCHEMA.FUNCTIONS", await RowsAsync(session, registered), _registered);
        Check("in process: a domain column, application casts and a cast to DATE", await RowsAsync(session, domains), _domains);
        CheckFailure("in process: the domain's check refuses a row",
            await FailureAsync(() => session.ExecuteAsync(domainRefusedInsert, RefusedParameters, CancellationToken.None).AsTask()),
            "DOMAIN constraint 'email' on 'dbo.customers' was violated");
        CheckFailure("in process: the declared CHECK refuses a row",
            await FailureAsync(() => session.ExecuteAsync(refusedInsert, RefusedParameters, CancellationToken.None).AsTask()),
            "CHECK constraint 'ck_name' on 'dbo.customers' was violated");
        CheckFailure("in process: a throwing function is CS05007",
            await FailureAsync(() => RowsAsync(session, "SELECT clamp(1, 5, 0) FROM customers")),
            "CS05007: Function 'clamp' failed: '5' cannot be greater than 0.");
        CheckFailure("in process: a CAST no cast performs is CS02011 while planning",
            await FailureAsync(() => RowsAsync(session, cannotCast)),
            "CS02011: Cannot CAST type BOOLEAN to DATE");
    }

    // A row whose name slugifies to nothing, which the declared CHECK refuses.
    private const string refusedInsert = "INSERT INTO customers (Id, Name, Score, Active, Token) VALUES (3, '!!!', 1, TRUE, @token)";

    // A row whose email the email domain's check refuses.
    private const string domainRefusedInsert =
        "INSERT INTO customers (Id, Name, Score, Active, Token, Email) VALUES (4, 'Mary Somerville', 1, TRUE, @token, 'nobody')";

    private static Dictionary<string, object?> RefusedParameters => new() { ["token"] = Token(3) };

    private static Guid Token(int value) => new(value, 0, 0, [0, 0, 0, 0, 0, 0, 0, 0]);

    private static async Task RunOverTheWireAsync(InMemoryConnectionListener listener)
    {
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = databaseName, Principal = "aot", EndPoint = listener.EndPoint },
            ConnectionFactory = listener.CreateFactory(),
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using SqlConnection connection = await client.ConnectAsync(timeout.Token);
        var arrayResult = await connection.QueryAsync("SELECT items, @words FROM array_native WHERE items = @items",
            new Dictionary<string, object?> { ["items"] = new int?[] { 1, null, 3 }, ["words"] = new string?[] { "a,b", null } }, timeout.Token);
        Check("wire array metadata", arrayResult.Columns[0].ElementType == DatabaseType.Int32, true);
        Check("wire nullable integers", arrayResult[0].GetFieldValue<int?[]>(0)!.SequenceEqual(new int?[] { 1, null, 3 }), true);
        Check("wire nullable strings", arrayResult[0].GetFieldValue<string?[]>(1)!.SequenceEqual(new string?[] { "a,b", null }), true);
        using var copyCsv = new MemoryStream();
        Check("over the wire: COPY row count", await connection.CopyToAsync("COPY copy_native(flag,id) TO STDOUT (FORMAT csv, HEADER, FORCE_QUOTE *)", copyCsv, timeout.Token), 2L);
        Check("over the wire: COPY CSV and header", Encoding.UTF8.GetString(copyCsv.ToArray()), "flag,id\n\"TRUE\",\"1\"\n,\"2\"\n");
        await connection.ExecuteAsync("CREATE TABLE truncate_native (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY)", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("INSERT INTO truncate_native DEFAULT VALUES", cancellationToken: timeout.Token);
        Check("over the wire: TRUNCATE zero completion", await connection.ExecuteAsync("TRUNCATE TABLE ONLY truncate_native CONTINUE IDENTITY RESTRICT", cancellationToken: timeout.Token), 0L);
        await connection.ExecuteAsync("INSERT INTO truncate_native DEFAULT VALUES", cancellationToken: timeout.Token);
        Check("over the wire: TRUNCATE CONTINUE IDENTITY", await RowsAsync(connection, "SELECT id FROM truncate_native", timeout.Token), [[2L]]);
        await connection.ExecuteAsync("TRUNCATE truncate_native RESTART IDENTITY CASCADE", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("INSERT INTO truncate_native DEFAULT VALUES", cancellationToken: timeout.Token);
        Check("over the wire: TRUNCATE RESTART IDENTITY", await RowsAsync(connection, "SELECT id FROM truncate_native", timeout.Token), [[1L]]);
        Check("over the wire: CTAS copied completion", await connection.ExecuteAsync("CREATE TABLE ctas_native (copied) AS SELECT id FROM truncate_native WITH DATA", cancellationToken: timeout.Token), 1L);
        Check("over the wire: CTAS inferred rows", await RowsAsync(connection, "SELECT copied FROM ctas_native", timeout.Token), [[1L]]);
        Check("over the wire: CTAS no-data completion", await connection.ExecuteAsync("CREATE TABLE ctas_empty AS SELECT CAST('bad' AS INT) AS value WITH NO DATA", cancellationToken: timeout.Token), 0L);
        Check("over the wire: CTAS no-data skips evaluation", await RowsAsync(connection, "SELECT * FROM ctas_empty", timeout.Token), []);

        await connection.ExecuteAsync("CREATE SCHEMA wire_namespace", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("CREATE TABLE wire_namespace.t(id INT PRIMARY KEY)", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("CREATE TABLE namespace_external(pid INT REFERENCES wire_namespace.t(id))", cancellationToken: timeout.Token);
        Check("over the wire: CREATE SCHEMA and SCHEMATA", await RowsAsync(connection,
            "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = 'wire_namespace'", timeout.Token), [["wire_namespace"]]);
        CheckFailure("over the wire: DROP SCHEMA RESTRICT", await FailureAsync(async () =>
            await connection.ExecuteAsync("DROP SCHEMA wire_namespace RESTRICT", cancellationToken: timeout.Token)), "CS03030");
        await connection.ExecuteAsync("DROP SCHEMA wire_namespace CASCADE", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("INSERT INTO namespace_external VALUES (99)", cancellationToken: timeout.Token);
        Check("over the wire: CASCADE retains external tables", await RowsAsync(connection,
            "SELECT pid FROM namespace_external", timeout.Token), [[99]]);
        Check("over the wire: view join", await RowsAsync(connection, "SELECT v.n FROM native_view v JOIN sql_defined t ON v.n = t.n + 1", timeout.Token), [[5]]);
        CheckFailure("over the wire: view read-only", await FailureAsync(async () => await connection.ExecuteAsync("DELETE FROM native_view", cancellationToken: timeout.Token)), "read-only");
        Check("over the wire: OFFSET FETCH", await RowsAsync(connection, "SELECT Id FROM customers ORDER BY Id OFFSET 1 ROW FETCH NEXT ROW ONLY", timeout.Token), [[2L]]);
        Check("over the wire: OFFSET before LIMIT", await RowsAsync(connection, "SELECT Id FROM customers ORDER BY Id OFFSET 1 LIMIT 1", timeout.Token), [[2L]]);
        foreach (string grouping in new[] { "", " GROUP BY g" })
        {
            Check("over the wire: DISTINCT, ALL and ordered aggregates" + grouping, await RowsAsync(connection,
                "SELECT COUNT(DISTINCT id), COUNT(ALL id), SUM(DISTINCT id), SUM(ALL id), STRING_AGG(CAST(id AS TEXT), ',' ORDER BY id DESC), LISTAGG(DISTINCT CAST(id AS TEXT)) WITHIN GROUP (ORDER BY CAST(id AS TEXT)) FROM aggregate_guard" + grouping, timeout.Token), [[2L, 3L, 3m, 5m, "2,2,1", "12"]]);
            Check("over the wire: single string aggregate" + grouping, await RowsAsync(connection,
                "SELECT STRING_AGG(CAST(id AS TEXT), ',') FROM aggregate_guard WHERE id = 1" + grouping, timeout.Token), [["1"]]);
        }
        Check("over the wire: TOP after sorting", await RowsAsync(connection, "SELECT TOP 1 Id FROM customers ORDER BY Id DESC", timeout.Token), [[2L]]);

        Check("over the wire: directed range and reversed output", await RowsAsync(connection,
            "SELECT id FROM directed_guard WHERE a=1 AND b>1 ORDER BY b ASC", timeout.Token), [[1], [2]]);
        Check("over the wire: directed NULL placement", await RowsAsync(connection,
            "SELECT id FROM directed_guard WHERE a=1 ORDER BY b ASC NULLS FIRST", timeout.Token), [[3], [1], [2]]);
        await connection.ExecuteAsync("CREATE SEQUENCE wire_sequence START 40", cancellationToken: timeout.Token);
        Check("over the wire: sequence values", await RowsAsync(connection,
            "SELECT NEXT VALUE FOR wire_sequence, NEXT VALUE FOR wire_sequence, nextval('wire_sequence')", timeout.Token), [[40L, 40L, 41L]]);
        await connection.ExecuteAsync("ALTER SEQUENCE wire_sequence RESTART WITH 50", cancellationToken: timeout.Token);
        Check("over the wire: sequence restart", await RowsAsync(connection, "SELECT nextval('wire_sequence'), lastval()", timeout.Token), [[50L, 50L]]);
        await connection.ExecuteAsync("DROP SEQUENCE wire_sequence", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("CREATE TABLE identity_wire (id INT IDENTITY(10,2))", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("INSERT INTO identity_wire DEFAULT VALUES", cancellationToken: timeout.Token);
        CheckFailure("over the wire: ALWAYS IDENTITY rejects explicit values", await FailureAsync(async () =>
            await connection.ExecuteAsync("INSERT INTO identity_wire VALUES (1)", cancellationToken: timeout.Token)), "CS03025");
        var returned = await connection.QueryAsync("INSERT INTO returning_native DEFAULT VALUES RETURNING *", cancellationToken: timeout.Token);
        Check("over the wire: RETURNING affected count", returned.AffectedCount, 1L);
        Check("over the wire: RETURNING identity", returned[0].GetInt32(0), 2);
        var upserted = await connection.QueryAsync(
            "INSERT INTO upsert_native VALUES (1, 20), (3, 30) ON CONFLICT (id) DO UPDATE SET value = EXCLUDED.value RETURNING id, value", cancellationToken: timeout.Token);
        Check("over the wire: ON CONFLICT affected count", upserted.AffectedCount, 2L);
        Check("over the wire: ON CONFLICT EXCLUDED RETURNING", upserted.Select(row => new object?[] { row.GetInt32(0), row.GetInt32(1) }).ToArray(), [[1, 20], [3, 30]]);
        Check("over the wire: DELETE RETURNING", await RowsAsync(connection, "DELETE FROM returning_native WHERE id = 1 RETURNING value", timeout.Token), [[4]]);
        await connection.ExecuteAsync("INSERT INTO joined_native VALUES(1,4)", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("DELETE FROM source_native", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("INSERT INTO source_native VALUES(1,9)", cancellationToken: timeout.Token);
        Check("over the wire: UPDATE FROM", await RowsAsync(connection, "UPDATE joined_native SET value=s.v FROM source_native AS s WHERE joined_native.id=s.id RETURNING joined_native.value,s.v", timeout.Token), [[9,9]]);
        await connection.ExecuteAsync("INSERT INTO source_native VALUES(1,9)", cancellationToken: timeout.Token);
        CheckFailure("over the wire: UPDATE FROM cardinality", await FailureAsync(() => RowsAsync(connection, "UPDATE joined_native SET value=s.v FROM source_native AS s WHERE joined_native.id=s.id", timeout.Token)), "CS05068");
        Check("over the wire: DELETE USING deduplication", await RowsAsync(connection, "DELETE FROM joined_native USING source_native AS s WHERE joined_native.id=s.id RETURNING joined_native.value,s.v", timeout.Token), [[9,9]]);
        Check("over the wire: IDENTITY leaves connection usable", await RowsAsync(connection, "SELECT id FROM identity_wire", timeout.Token), [[10]]);
        await connection.ExecuteAsync("CREATE TABLE default_wire (id INT DEFAULT 7 NOT NULL, label TEXT DEFAULT 'seed', note INT)", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("INSERT INTO default_wire (label, id) VALUES (DEFAULT, 1), (NULL, 2)", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("INSERT INTO default_wire (label) DEFAULT VALUES", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("UPDATE default_wire SET label = DEFAULT, note = DEFAULT WHERE id = 2", cancellationToken: timeout.Token);
        Check("over the wire: DEFAULT items, DEFAULT VALUES and UPDATE DEFAULT",
            await RowsAsync(connection, "SELECT id, label, note FROM default_wire ORDER BY id", timeout.Token),
            [[1, "seed", null], [2, "seed", null], [7, "seed", null]]);

        Check("over the wire: CHAR storage, cast, length, concat, LIKE and seek", await RowsAsync(connection, characters, timeout.Token), _characters);
        var explained = await RowsAsync(connection, "EXPLAIN SELECT c FROM fixed_codes WHERE c = 'a'", timeout.Token);
        Check("over the wire: EXPLAIN uses existing result rows", explained.Any(row => Equals(row[2], "IndexOnlyScan") && row[4] is string && row.Length == 8), true);
        var mergePlan = await RowsAsync(connection, "EXPLAIN " + mergeBinding, timeout.Token);
        Check("over the wire: MERGE binding and ordered actions", mergePlan.Any(row => Equals(row[2], "Merge")) &&
            mergePlan.Count(row => Equals(row[2], "MergeAction")) == 3, true);
        var merged = await RowsAsync(connection, mergeBinding, timeout.Token);
        Check("over the wire: MERGE actions execute", merged.Length == 3 && merged.All(row => Equals(row[0], "UPDATE")), true);
        var hashAnalysis = await RowsAsync(connection,
            "EXPLAIN ANALYZE SELECT l.id FROM hash_left l JOIN hash_right r ON l.k=r.k", timeout.Token);
        Check("over the wire: hash analysis keeps typed counts", hashAnalysis.Any(row => Equals(row[2], "JoinStep") && Equals(row[7], 80L) && row.Length == 8), true);
        Check("over the wire: all CAST families", await RowsAsync(connection, allCasts, timeout.Token), _allCasts);
        Check("over the wire: JSON access and scalar conversions", await RowsAsync(connection, jsonAccess, timeout.Token), _jsonAccess);
        Check("over the wire: SQL/JSON path clauses and coercions", await RowsAsync(connection, jsonPaths, timeout.Token), _jsonPaths);
        Check("over the wire: distinct truth tests and ESCAPE", await RowsAsync(connection, predicates, timeout.Token), _predicates);
        Check("over the wire: integer bitwise types and precedence", await RowsAsync(connection, bitwise, timeout.Token), _bitwise);
        Check("over the wire: ordinary folded LIKE anchors", await RowsAsync(connection,
            "SELECT RPAD('a', 200000, 'a') COLLATE case_insensitive LIKE '%a', " +
            "(RPAD('z', 199997, 'z') || 'abc') COLLATE case_insensitive LIKE '%abc%', " +
            "(RPAD('a', 199988, 'a') || '@example.com') COLLATE case_insensitive LIKE '%@example.com', " +
            "('abc' || RPAD('z', 199997, 'z')) COLLATE case_insensitive LIKE 'abc%', " +
            "RPAD('a', 200000, 'a') COLLATE case_insensitive LIKE 'abc%', " +
            "RPAD('a', 200000, 'a') COLLATE case_insensitive NOT LIKE '%b' FROM customers WHERE Id = 1", timeout.Token), [[true, true, true, true, false, true]]);
        CheckFailure("over the wire: invalid ESCAPE", await FailureAsync(() => RowsAsync(connection,
            "SELECT Name LIKE 'x!' ESCAPE '!' FROM customers", timeout.Token)), "CS02034");
        Check("over the wire: parameter ESCAPE", await RowsAsync(connection,
            "SELECT '50%' LIKE '50!%' ESCAPE @e FROM customers WHERE Id = 1", timeout.Token,
            new Dictionary<string, object?> { ["e"] = "!" }), [[true]]);
        Check("over the wire: RIGHT normalization", await RowsAsync(connection, rightJoin, timeout.Token), [[1L, 1L], [null, 2L]]);
        Check("over the wire: FULL coalesces both unmatched sides", await RowsAsync(connection, fullJoin, timeout.Token), [[1L, 1L, null], [2L, 2L, null], [3L, null, 3L]]);
        Check("over the wire: FULL merged grouping keys", await RowsAsync(connection, fullGroup, timeout.Token), [[1L, 1L], [2L, 1L], [3L, 1L]]);
        Check("over the wire: three-way USING and LEFT", await RowsAsync(connection, expandedJoin, timeout.Token), [[1L, 1L], [2L, null]]);
        Check("over the wire: comma and CROSS", await RowsAsync(connection, crossJoin, timeout.Token), [[8L]]);
        Check("over the wire: large greedy join", await RowsAsync(connection, _largeJoin, timeout.Token), [[1L, 1L]]);
        Check("over the wire: greedy EXPLAIN", (await RowsAsync(connection, "EXPLAIN " + _largeJoin, timeout.Token)).SelectMany(row => row).OfType<string>()
            .Any(detail => detail.Contains("join_search=greedy_connected", StringComparison.Ordinal)), true);
        Check("over the wire: set operations", await RowsAsync(connection, setOperations, timeout.Token), [[2L]]);
        Check("over the wire: set subquery", await RowsAsync(connection, "SELECT Id FROM customers WHERE Id IN (SELECT Id FROM customers EXCEPT SELECT Id FROM customers WHERE Id = 1)", timeout.Token), [[2L]]);
        Check("over the wire: quantified correlation", await RowsAsync(connection, "SELECT c.Id, c.Id >= ALL (SELECT d.Id FROM customers d WHERE d.Id <= c.Id), c.Id = SOME (SELECT d.Id FROM customers d WHERE d.Id > c.Id), (SELECT 1 / (c.Id - c.Id)) = ANY (SELECT d.Id FROM customers d WHERE d.Id = c.Id AND FALSE) FROM customers c ORDER BY c.Id", timeout.Token), [[1L, true, false, false], [2L, true, false, false]]);
        Check("over the wire: LEFT JOIN LATERAL", await RowsAsync(connection, lateralJoin, timeout.Token), [[1L, 1L], [2L, null]]);
        Check("over the wire: renamed derived join", await RowsAsync(connection, derivedJoin, timeout.Token), [[1L]]);
        Check("over the wire: chained CTEs", await RowsAsync(connection,
            "WITH a AS (SELECT Id FROM customers), b AS (SELECT Id FROM a) SELECT Id FROM b ORDER BY Id", timeout.Token), [[1L], [2L]]);
        Check("over the wire: recursive shared demand (#1719)", await RowsAsync(connection,
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) SELECT a.n,b.n FROM r a CROSS JOIN r b LIMIT 3", timeout.Token), [[1L, 1L], [1L, 2L], [1L, 3L]]);
        Check("over the wire: recursive DISTINCT fixpoint (#1719)", await RowsAsync(connection,
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION SELECT n FROM r) SELECT n FROM r", timeout.Token), [[1L]]);
        await connection.ExecuteAsync("CREATE TABLE cte_wire (id BIGINT)", cancellationToken: timeout.Token);
        Check("over the wire: WITH INSERT", await connection.ExecuteAsync(
            "WITH a AS (SELECT Id FROM customers) INSERT INTO cte_wire SELECT Id FROM a", cancellationToken: timeout.Token), 2L);
        Check("over the wire: WITH UPDATE", await connection.ExecuteAsync(
            "WITH a AS (SELECT id FROM cte_wire) UPDATE cte_wire SET id = id + 10 WHERE id IN (SELECT id FROM a)", cancellationToken: timeout.Token), 2L);
        Check("over the wire: WITH DELETE", await connection.ExecuteAsync(
            "WITH a AS (SELECT id FROM cte_wire) DELETE FROM cte_wire WHERE id IN (SELECT id FROM a)", cancellationToken: timeout.Token), 2L);
        CheckFailure("over the wire: correlated cardinality", await FailureAsync(() => RowsAsync(connection, correlatedCardinality, timeout.Token)), "one row");
        Check("over the wire: correlated scalar EXISTS and IN after failure", await RowsAsync(connection, correlatedRows, timeout.Token), [[1L, 100L], [2L, 200L]]);
        Check("over the wire: correlated UPDATE", await connection.ExecuteAsync("UPDATE subquery_guard SET id = id WHERE EXISTS (SELECT u.id FROM subquery_guard u WHERE u.id = subquery_guard.id)", cancellationToken: timeout.Token), 1L);
        Check("over the wire: correlated DELETE", await connection.ExecuteAsync("DELETE FROM subquery_guard WHERE id IN (SELECT u.id FROM subquery_guard u WHERE u.id = subquery_guard.id)", cancellationToken: timeout.Token), 1L);
        Check("over the wire: ALTER TYPE, rename and frozen missing values", await RowsAsync(connection, "SELECT value FROM altered_guard ORDER BY id", timeout.Token), [[8L], [-7L]]);
        Check("over the wire: a value stored outside its row", await RowsAsync(connection, "SELECT id, value FROM large_guard", timeout.Token), [[2, _largeText]]);
        Check("over the wire: T1 scalars and transaction clock", await RowsAsync(connection, t1Scalars, timeout.Token), _t1Scalars);
        Check("over the wire: strict typed literals", await RowsAsync(connection, typedLiterals, timeout.Token), _typedLiterals);
        Check("over the wire: ISO type names and SQL Server lexical aliases", await RowsAsync(connection, typeAliases, timeout.Token), _typeAliases);
        var fixedCodes = await connection.QueryAsync(characters, cancellationToken: timeout.Token);
        Check("over the wire: CHAR type", fixedCodes.Columns[0].Type == Types.DatabaseType.Character, true);
        Check("over the wire: CHAR length", fixedCodes.Columns[0].MaxLength == 3, true);
        Check("over the wire: scalars of every arity, strict and non-strict", await RowsAsync(connection, projection, timeout.Token), _projection);
        Check("over the wire: typed and hand-written aggregates", await RowsAsync(connection, aggregates, timeout.Token), _aggregates);
        Check("over the wire: grouping sets and subtotal masks", await RowsAsync(connection, groupingSets, timeout.Token),
            [[false,0,0,1L,200m],[true,0,0,1L,100m],[null,1,1,2L,300m]]);
        Check("over the wire: correlated grouping masks", await RowsAsync(connection, outerGrouping, timeout.Token),
            [[false,0,0,1L],[true,0,0,1L],[null,1,1,2L]]);
        Check("over the wire: FILTER and Boolean/statistical aggregates", await RowsAsync(connection, aggregateFilter, timeout.Token),
            [[2L, null, true, true, true, 5000m, 5000m, 50m, 2500d, 1d]]);
        Check("over the wire: COHESION_SCHEMA.FUNCTIONS", await RowsAsync(connection, registered, timeout.Token), _registered);
        Check("over the wire: a domain column, application casts and a cast to DATE", await RowsAsync(connection, domains, timeout.Token), _domains);
        CheckFailure("over the wire: the domain's check refuses a row",
            await FailureAsync(() => connection.ExecuteAsync(domainRefusedInsert, RefusedParameters, timeout.Token).AsTask()),
            "DOMAIN constraint 'email' on 'dbo.customers' was violated");
        CheckFailure("over the wire: the declared CHECK refuses a row",
            await FailureAsync(() => connection.ExecuteAsync(refusedInsert, RefusedParameters, timeout.Token).AsTask()),
            "CHECK constraint 'ck_name' on 'dbo.customers' was violated");
        CheckFailure("over the wire: a throwing function is CS05007",
            await FailureAsync(() => RowsAsync(connection, "SELECT clamp(1, 5, 0) FROM customers", timeout.Token)),
            "CS05007: Function 'clamp' failed: '5' cannot be greater than 0.");
        CheckFailure("over the wire: a CAST no cast performs is CS02011 while planning",
            await FailureAsync(() => RowsAsync(connection, cannotCast, timeout.Token)),
            "CS02011: Cannot CAST type BOOLEAN to DATE");
        Check("over the wire: the parameterized call folds",
            await RowsAsync(connection, "SELECT slugify(@text) AS s FROM customers WHERE Id = 1", timeout.Token,
                new Dictionary<string, object?> { ["text"] = " Hello, World " }),
            [["hello-world"]]);
    }

    /// <summary>Lower case, letters and digits kept, every run of spaces one hyphen, everything else dropped.</summary>
    private static string Slugify(string text)
    {
        var slug = new StringBuilder(text.Length);
        foreach (char character in text.Trim())
        {
            if (char.IsLetterOrDigit(character))
            {
                slug.Append(char.ToLowerInvariant(character));
            }
            else if (character == ' ' && slug.Length > 0 && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }

        return slug.ToString();
    }

    internal static async Task<object?[][]> RowsAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken = default)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            var values = new object?[row.FieldCount];
            for (int field = 0; field < values.Length; field++)
            {
                values[field] = row.GetValue(field);
            }

            rows.Add(values);
        }

        return [.. rows];
    }

    private static async Task<object?[][]> RowsFromResultAsync(DatabaseResultSet result, CancellationToken cancellationToken = default)
    {
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return [.. rows];
    }

    private static async Task<object?[][]> RowsAsync(SqlConnection connection, string sql, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        SqlResultSet result = await connection.QueryAsync(sql, parameters, cancellationToken);
        return [.. result.Select(static row => Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray())];
    }

    private static async Task<string> FailureAsync(Func<Task> statement)
    {
        try
        {
            await statement();
            return "(no failure)";
        }
        catch (Exception exception) when (exception is DatabaseException or SqlClientException)
        {
            // Exercise the plain-data diagnostics carrier under NativeAOT too. The code travels
            // only in the diagnostics, in process and over the wire; the message text has none.
            return exception switch
            {
                DatabaseException { Diagnostics.Count: > 0 } failure => $"{failure.Diagnostics[0].Code}: {failure.Message}",
                SqlClientException { Diagnostics.Count: > 0 } failure => $"{failure.Diagnostics[0].Code}: {failure.Message}",
                _ => exception.Message
            };
        }
    }

    private static void Check(string name, object?[][] actual, object?[][] expected)
        => Check(name, Format(actual), Format(expected));

    private static void Check<T>(string name, T actual, T expected)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected))
        {
            _passed++;
            Console.WriteLine($"check {name}: ok");
        }
        else
        {
            Fail(name, $"expected {expected}, got {actual}");
        }
    }

    private static void CheckFailure(string name, string message, string expected)
    {
        if (message.Contains(expected, StringComparison.Ordinal))
        {
            _passed++;
            Console.WriteLine($"check {name}: ok");
        }
        else
        {
            Fail(name, $"expected a failure containing '{expected}', got '{message}'");
        }
    }

    private static void Fail(string name, string detail)
    {
        _failed++;
        Console.WriteLine($"check {name}: FAILED {detail}");
    }

    // Rows as text, each value with its CLR type, so a value the wire decodes as another type fails. A
    // decimal is written without trailing zeros: its scale is not what the check is about.
    private static string Format(object?[][] rows)
        => string.Join(" | ", rows.Select(static row => string.Join(", ", row.Select(static value => value switch
        {
            null => "NULL",
            byte[] bytes => Convert.ToHexString(bytes) + ":Binary",
            decimal number => number.ToString("0.############", CultureInfo.InvariantCulture) + ":Decimal",
            _ => string.Create(CultureInfo.InvariantCulture, $"{value}:{value.GetType().Name}"),
        }))));
}
