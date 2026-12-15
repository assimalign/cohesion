using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlArrayPersistenceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Array constraints, generation, defaults and overloads bind after reopen")]
    public async Task OpenAsync_ArrayDefinitions_ShouldEnforceAndEvaluate()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("array-storage", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, "CREATE FUNCTION extend(a INT[]) RETURNS INT[] IMMUTABLE RETURN a || 9");
            await ExecuteAsync(session, "CREATE FUNCTION extend(a TEXT[]) RETURNS TEXT[] IMMUTABLE RETURN array_append(a,'z')");
            await ExecuteAsync(session, """
                CREATE TABLE items(
                    id INT PRIMARY KEY,
                    a INT[] DEFAULT ARRAY[1,NULL,3] CHECK (cardinality(a)<=4),
                    b INT[] GENERATED ALWAYS AS (extend(a[1:2])) STORED,
                    part TEXT[] DEFAULT regexp_split_to_array('a,b',','),
                    hit TEXT[] GENERATED ALWAYS AS (regexp_match(part[1], '(a)')) STORED,
                    CHECK (a IS NULL OR a @> '{1}'::INT[]))
                """);
            await ExecuteAsync(session, "INSERT INTO items(id) VALUES(1)");
            await ExecuteAsync(session, "ALTER TABLE items ADD tags TEXT[] DEFAULT ARRAY['a,b','can''t',NULL]");
            await ExecuteAsync(session, "ALTER TABLE items ALTER tags SET DEFAULT '{later}'");
            await ExecuteAsync(session, "CREATE VIEW projected AS SELECT id,a,b,extend(part) AS more,hit,tags FROM items");
        }
        await using var reopened = SqlDatabaseEngine.Create("array-storage", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        await ExecuteAsync(reader, "INSERT INTO items(id) VALUES(2)");
        await RefuseAsync(reader, "INSERT INTO items(id,a) VALUES(3,ARRAY[1,2,3,4,5])", "CS03038");
        await RefuseAsync(reader, "UPDATE items SET a=ARRAY[2] WHERE id=1", "CS03038");
        await ExecuteAsync(reader, "UPDATE items SET a=ARRAY[1,4] WHERE id=2");
        (await RowsAsync(reader, "SELECT a::TEXT,b::TEXT,more::TEXT,hit::TEXT,tags::TEXT FROM projected ORDER BY id"))
            .ShouldBe(new object?[][] {
                ["{1,NULL,3}", "{1,NULL,9}", "{a,b,z}", "{a}", """{"a,b",can't,NULL}"""],
                ["{1,4}", "{1,4,9}", "{a,b,z}", "{a}", "{later}"],
            });
        var rows = await RowsAsync(reader, "SELECT a FROM projected WHERE id=1");
        rows[0][0].ShouldBeOfType<int?[]>()[0] = 88;
        (await RowsAsync(reader, "SELECT a[1] FROM projected WHERE id=1"))[0][0].ShouldBe(1);
        (await RowsAsync(reader, "SELECT parameter_types, return_type FROM cohesion_schema.functions WHERE function_name='extend' ORDER BY parameter_types"))
            .ShouldBe(new object?[][] { ["INTEGER[]", "INTEGER[]"], ["TEXT[]", "TEXT[]"] });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Relational array definitions retain input scope and output types")]
    public async Task OpenAsync_ArrayQueries_ShouldRebindViewsAndFunctions()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("array-queries", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE items(id INT,a INT[])");
            await ExecuteAsync(session, "CREATE VIEW flat AS SELECT id,x,n FROM items, unnest(a) WITH ORDINALITY u(x,n)");
            await ExecuteAsync(session, "CREATE VIEW grouped_items AS SELECT id,array_agg(x ORDER BY n) AS a FROM flat GROUP BY id");
            await ExecuteAsync(session, "CREATE VIEW ordered_items AS SELECT id, ARRAY(SELECT x FROM unnest(a) AS u(x) ORDER BY x NULLS LAST) AS a FROM items");
            await ExecuteAsync(session, "CREATE FUNCTION sorted(a INT[]) RETURNS INT[] STABLE RETURN ARRAY(SELECT x FROM unnest(a) AS u(x) ORDER BY x NULLS LAST)");
            await ExecuteAsync(session, "CREATE FUNCTION collected(a INT[]) RETURNS INT[] STABLE RETURN (SELECT array_agg(x ORDER BY x NULLS LAST) FROM unnest(a) u(x))");
            await ExecuteAsync(session, "CREATE FUNCTION emit(a INT[]) RETURNS TABLE(v INT[]) STABLE BEGIN ATOMIC SELECT a; END");
            await ExecuteAsync(session, "CREATE FUNCTION flags(a BOOLEAN[]) RETURNS TEXT[] IMMUTABLE RETURN a");
            await ExecuteAsync(session, "CREATE FUNCTION joined(a INT[]) RETURNS TEXT IMMUTABLE RETURN a");
            await ExecuteAsync(session, "CREATE FUNCTION rounded(a NUMERIC[]) RETURNS INT[] STABLE RETURN (SELECT a)");
            await RefuseAsync(session, "CREATE FUNCTION wrong(a TEXT[]) RETURNS INT[] IMMUTABLE RETURN a", "CS03301");
        }
        await using var reopened = SqlDatabaseEngine.Create("array-queries", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        await ExecuteAsync(reader, "INSERT INTO items VALUES(1,ARRAY[3,NULL,1])");
        (await RowsAsync(reader, "SELECT a::TEXT,sorted(a)::TEXT,collected(a)::TEXT FROM grouped_items"))
            .ShouldBe(new object?[][] { ["{3,NULL,1}", "{1,3,NULL}", "{1,3,NULL}"] });
        (await RowsAsync(reader, "SELECT a::TEXT FROM ordered_items"))[0][0].ShouldBe("{1,3,NULL}");
        (await RowsAsync(reader, "SELECT v::TEXT FROM emit(ARRAY[4,5])"))[0][0].ShouldBe("{4,5}");
        (await RowsAsync(reader, "SELECT flags(ARRAY[TRUE,FALSE])::TEXT,joined(ARRAY[1,NULL]),rounded(ARRAY[1.5,-2.5])::TEXT"))
            .ShouldBe(new object?[][] { ["{true,false}", "{1,NULL}", "{2,-3}"] });
        await RefuseAsync(reader, "CREATE OR REPLACE VIEW ordered_items AS SELECT id,ARRAY[2::BIGINT] AS a FROM items", "CS03033");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - ALTER converts elements, rebuilds indexes and rolls back conversion failures")]
    public async Task ExecuteAsync_ArrayRewrite_ShouldBeAtomic()
    {
        await using var engine = SqlDatabaseEngine.Create("array-alter", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,v INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,2),(2,70000),(3,NULL)");
        await RefuseAsync(session, "ALTER TABLE t ALTER v TYPE INT[]", "CS02064");
        await ExecuteAsync(session, "ALTER TABLE t ALTER v TYPE INT[] USING ARRAY[v,NULL]");
        await ExecuteAsync(session, "CREATE UNIQUE INDEX by_v ON t(v)");
        await ExecuteAsync(session, "ALTER TABLE t ALTER v SET DEFAULT ARRAY[7]");
        await ExecuteAsync(session, "ALTER TABLE t ADD CHECK (cardinality(v)>0)");
        await ExecuteAsync(session, "ALTER TABLE t ALTER v TYPE BIGINT[]");
        await ExecuteAsync(session, "INSERT INTO t(id) VALUES(4)");
        await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "ALTER TABLE t ALTER v TYPE SMALLINT[]"));
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        table!.Columns[1].Type.ElementType!.Type.ShouldBe(DatabaseType.Int64);
        (await RowsAsync(session, "SELECT v::TEXT FROM t ORDER BY id")).ShouldBe(new object?[][] {
            ["{2,NULL}"], ["{70000,NULL}"], ["{NULL,NULL}"], ["{7}"],
        });
        (await RowsAsync(session, "SELECT id FROM t WHERE v=ARRAY[70000,NULL]::BIGINT[]"))[0][0].ShouldBe(2);
        session.LastStatementMetrics!.AccessPath.ShouldBe("seek:by_v");
        await RefuseAsync(session, "INSERT INTO t VALUES(5,'{}')", "CS03038");
        await RefuseAsync(session, "INSERT INTO t VALUES(5,'{7}')", "CS03037");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array element metadata joins table and view columns by identifier")]
    public async Task ExecuteAsync_ElementTypes_ShouldReportFacets()
    {
        await using var engine = SqlDatabaseEngine.Create("array-schema", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(id INT,p NUMERIC(8,2)[],s VARCHAR(6)[])");
        await ExecuteAsync(session, "CREATE VIEW v AS SELECT p,s FROM t");
        (await RowsAsync(session, """
            SELECT e.object_type,c.dtd_identifier,c.data_type,e.data_type,e.character_maximum_length,
                   e.numeric_precision,e.numeric_scale,e.dtd_identifier
            FROM information_schema.columns c JOIN information_schema.element_types e
            ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name
               AND c.dtd_identifier=e.collection_type_identifier
            ORDER BY e.object_type,c.ordinal_position
            """)).ShouldBe(new object?[][] {
                ["TABLE","2","ARRAY","NUMERIC",null,8L,2L,"a2"],
                ["TABLE","3","ARRAY","CHARACTER VARYING",6L,null,null,"a3"],
                ["VIEW","1","ARRAY","NUMERIC",null,8L,2L,"a1"],
                ["VIEW","2","ARRAY","CHARACTER VARYING",6L,null,null,"a2"],
            });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CHECK cannot supply a missing partial index predicate")]
    public async Task ExecuteAsync_ArrayCheck_ShouldKeepPlanRestrictions()
    {
        await using var engine = SqlDatabaseEngine.Create("array-plan", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(id INT,a INT[] CHECK (a @> ARRAY[1]))");
        await ExecuteAsync(session, "CREATE INDEX limited ON t(id) WHERE a @> ARRAY[1]");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,NULL),(1,ARRAY[1])");
        await ExecuteAsync(session, "CREATE VIEW v AS SELECT id,a FROM t");
        foreach (var source in new[] { "t", "v" })
        {
            (await RowsAsync(session, $"SELECT id FROM {source} WHERE id=1")).Count.ShouldBe(2);
            session.LastStatementMetrics!.AccessPath.ShouldNotBe("seek:limited");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array expressions obey volatility and scalar placement rules")]
    [InlineData("CREATE TABLE t(a INT[] CHECK (1 = ANY (f(a))))", "CS03059")]
    [InlineData("CREATE TABLE t(a INT[],g INT[] GENERATED ALWAYS AS (f(a)) STORED)", "CS03087")]
    [InlineData("CREATE TABLE t(a INT[],g INT[] GENERATED ALWAYS AS (array_agg(1)) STORED)", "CS03087")]
    [InlineData("CREATE TABLE t(a INT[] DEFAULT array_agg(1))", "CS05013")]
    [InlineData("CREATE TABLE t(a INT[] CHECK (cardinality(array_agg(1))>0))", "CS05057")]
    [InlineData("CREATE TABLE t(a INT[] DEFAULT unnest(ARRAY[1]))", "CS01094")]
    [InlineData("CREATE TABLE t(a INT[] CHECK (unnest(a)>0))", "CS01094")]
    [InlineData("CREATE TABLE t(a INT[],g INT GENERATED ALWAYS AS (unnest(a)) STORED)", "CS01094")]
    public async Task ExecuteAsync_InvalidDefinition_ShouldRefuse(string sql, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("array-placement", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE FUNCTION f(a INT[]) RETURNS INT[] STABLE RETURN a");
        await RefuseAsync(session, sql, code);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Overloads and dependencies distinguish the parameter element after reopen")]
    public async Task OpenAsync_ArrayOverloads_ShouldRetainTheDeclaredElement()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("array-signature", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, "CREATE FUNCTION pick(v BIGINT[]) RETURNS BIGINT IMMUTABLE RETURN v[1]");
            await ExecuteAsync(session, "CREATE VIEW pinned AS SELECT pick(ARRAY[4]) AS first_v");
            await ExecuteAsync(session, "CREATE FUNCTION pick(v INT[]) RETURNS INT IMMUTABLE RETURN v[2]");
            await ExecuteAsync(session, "CREATE FUNCTION pick(v TEXT[]) RETURNS TEXT IMMUTABLE RETURN v[1]");
        }
        await using var reopened = SqlDatabaseEngine.Create("array-signature", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        (await RowsAsync(reader, "SELECT first_v,pick(ARRAY[2,3]),pick(ARRAY['x']) FROM pinned"))
            .ShouldBe(new object?[][] { [4L,3,"x"] });
        await RefuseAsync(reader, "DROP FUNCTION pick(BIGINT[])", "CS03302");
        await ExecuteAsync(reader, "DROP FUNCTION pick(TEXT[])");
        await RefuseAsync(reader, "SELECT pick(ARRAY['x'])", "CS01006");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array element casts and generation dependencies survive column changes")]
    public async Task ExecuteAsync_AlterDependencies_ShouldPreserveTheStoredContract()
    {
        await using var engine = SqlDatabaseEngine.Create("array-dependencies", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, """
            CREATE TABLE t(a INT[] CHECK(a @> ARRAY[2::INT]),
                b BIGINT[] GENERATED ALWAYS AS (a::BIGINT[]) STORED)
            """);
        await ExecuteAsync(session, "INSERT INTO t(a) VALUES(ARRAY[2,3])");
        await RefuseAsync(session, "ALTER TABLE t ALTER a TYPE BIGINT[]", "CS03056");
        await RefuseAsync(session, "ALTER TABLE t ALTER b TYPE INT[]", "CS03087");
        await ExecuteAsync(session, "ALTER TABLE t RENAME a TO input_values");
        await RefuseAsync(session, "UPDATE t SET input_values=ARRAY[1]", "CS03038");
        (await RowsAsync(session, "SELECT b::TEXT FROM t"))[0][0].ShouldBe("{2,3}");
        await ExecuteAsync(session, "CREATE TABLE indexed_items(id INT, a INT[])");
        await ExecuteAsync(session, "CREATE INDEX present ON indexed_items(id) WHERE a @> ARRAY[1]");
        await RefuseAsync(session, "ALTER TABLE indexed_items ALTER a TYPE BIGINT[]", "CS03083");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A default is independent of its frozen array backfill")]
    public async Task OpenAsync_AlterArrayDefault_ShouldKeepOldValues()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("array-missing", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE t(id INT)");
            await ExecuteAsync(session, "INSERT INTO t VALUES(1)");
            await ExecuteAsync(session, "ALTER TABLE t ADD a INT[] DEFAULT ARRAY[1,NULL]");
            await ExecuteAsync(session, "ALTER TABLE t ALTER a SET DEFAULT ARRAY[2,NULL]");
            await ExecuteAsync(session, "ALTER TABLE t ALTER a TYPE BIGINT[]");
        }
        await using var reopened = SqlDatabaseEngine.Create("array-missing", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        await ExecuteAsync(reader, "INSERT INTO t(id) VALUES(2)");
        (await RowsAsync(reader, "SELECT a::TEXT FROM t ORDER BY id")).ShouldBe(new object?[][] {
            ["{1,NULL}"], ["{2,NULL}"],
        });
        await ExecuteAsync(reader, "ALTER TABLE t ALTER a TYPE TEXT");
        await ExecuteAsync(reader, "INSERT INTO t(id) VALUES(3)");
        (await RowsAsync(reader, "SELECT a FROM t WHERE id=3"))[0][0].ShouldBe("{2,NULL}");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Scalar array calls and quantifiers preserve their operands in stored definitions")]
    public async Task OpenAsync_ArrayCalls_ShouldPreserveScalarSemantics()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("array-calls", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, """
                CREATE TABLE t(
                    id INT,
                    a INT[] DEFAULT array_cat(ARRAY[1,NULL],ARRAY[1,3]),
                    labels TEXT[] DEFAULT string_to_array('left,right',','),
                    positions INT[] GENERATED ALWAYS AS (array_positions(a,1)) STORED,
                    b INT[] GENERATED ALWAYS AS (array_prepend(0,array_remove(array_replace(a,NULL,2),3))) STORED,
                    CHECK (array_length(labels,1)=2 AND array_position(a,1)=1),
                    CHECK (1=ANY(a) AND 1=SOME(a) AND 0<ALL(a)))
                """);
            await ExecuteAsync(session, """
                CREATE VIEW v AS SELECT id,positions,b,array_to_string(labels,'/') AS label,
                    array_to_json(a) AS j,to_json(b) AS jb FROM t
                """);
        }
        await using var reopened = SqlDatabaseEngine.Create("array-calls", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        var functions = await RowsAsync(reader, "SELECT function_name,volatility FROM cohesion_schema.functions WHERE function_kind='SCALAR'");
        foreach (string name in new[]
        {
            "CARDINALITY", "ARRAY_LENGTH", "ARRAY_POSITION", "ARRAY_POSITIONS", "ARRAY_APPEND", "ARRAY_PREPEND",
            "ARRAY_CAT", "ARRAY_REMOVE", "ARRAY_REPLACE", "ARRAY_TO_STRING", "STRING_TO_ARRAY", "REGEXP_MATCH",
            "REGEXP_SPLIT_TO_ARRAY", "ARRAY_TO_JSON", "TO_JSON", "TO_JSONB",
        })
        {
            functions.Where(row => name.Equals(row[0])).Select(row => row[1]).Distinct().ShouldBe(new object?[] { "IMMUTABLE" }, name);
        }
        await ExecuteAsync(reader, "INSERT INTO t(id) VALUES(1)");
        await RefuseAsync(reader, "INSERT INTO t(id,a) VALUES(2,ARRAY[1,0])", "CS03038");
        await RefuseAsync(reader, "INSERT INTO t(id,a) VALUES(3,ARRAY[2,1])", "CS03038");
        (await RowsAsync(reader, "SELECT positions::TEXT,b::TEXT,label,j::TEXT,jb::TEXT FROM v"))
            .ShouldBe(new object?[][] { ["{1,3}", "{0,1,2,1}", "left/right", "[1,null,1,3]", "[0,1,2,1]"] });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Foreign keys retain array element compatibility across ALTER")]
    public async Task ExecuteAsync_ArrayForeignKey_ShouldCheckElementTypes()
    {
        await using var engine = SqlDatabaseEngine.Create("array-reference", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE parent(a INT[] PRIMARY KEY)");
        await RefuseAsync(session, "CREATE TABLE mismatch(a BIGINT[] REFERENCES parent(a))", "CS02055");
        await ExecuteAsync(session, "CREATE TABLE child(a INT[] REFERENCES parent(a))");
        await ExecuteAsync(session, "INSERT INTO parent VALUES(ARRAY[1,2])");
        await ExecuteAsync(session, "INSERT INTO child VALUES(ARRAY[1,2])");
        await RefuseAsync(session, "ALTER TABLE parent ALTER a TYPE BIGINT[]", "CS02055");
        await RefuseAsync(session, "ALTER TABLE child ALTER a TYPE BIGINT[]", "CS02055");
        (await RowsAsync(session, "SELECT child.a::TEXT FROM child JOIN parent ON child.a=parent.a"))
            .ShouldBe(new object?[][] { ["{1,2}"] });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Rewriting an element modifier applies assignment bounds to all values")]
    public async Task ExecuteAsync_ArrayModifiers_ShouldDistinguishUsingCast()
    {
        await using var engine = SqlDatabaseEngine.Create("array-modifiers", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(id INT,a VARCHAR(8)[])");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'{a,NULL}'),(2,'{long}')");
        await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "ALTER TABLE t ALTER a TYPE VARCHAR(2)[]"));
        (await RowsAsync(session, "SELECT a::TEXT FROM t ORDER BY id"))
            .ShouldBe(new object?[][] { ["{a,NULL}"], ["{long}"] });
        await ExecuteAsync(session, "ALTER TABLE t ALTER a TYPE VARCHAR(2)[] USING a::VARCHAR(2)[]");
        (await RowsAsync(session, "SELECT a::TEXT FROM t ORDER BY id"))
            .ShouldBe(new object?[][] { ["{a,NULL}"], ["{lo}"] });
        (await RowsAsync(session, "SELECT character_maximum_length FROM information_schema.element_types WHERE object_name='t'"))
            .ShouldBe(new object?[][] { [2L] });
    }

    private static async Task RefuseAsync(SqlDatabaseSession session, string sql, string code)
    {
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
        failure.Diagnostics.Select(item => item.Code).ShouldContain(code, sql + " " + failure.Message);
    }
}
