using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    // The portable document can describe composite keys, index predicates and referential
    // actions that the row builder cannot declare. Run the add-on's exact script for those.
    private ValueTask<SqlDatabaseEngine> ApplyDocumentAsync(SqlCompiledSchema desired, SqlCompiledSchema? source = null)
    {
        var step = new SqlSchemaTransition(source is null ? 0 : 1, source?.Hash, desired.Hash);
        var script = SqlSchemaSupplier.Compile(step, source, desired, CancellationToken.None, out _);
        return Builder().AddDatabase("app", db => db
            .Script(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable)
            .Script(script.Name, script.Sql)).BuildAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Cyclic references are enforced after both tables exist")]
    public async Task BuildAsync_CyclicReferences_ShouldEnforceBothSidesAcrossRestart()
    {
        // Arrange
        var schema = SqlSchema.Create("app", db => db.Schema(s =>
        {
            s.Table("a_left", t =>
            {
                t.Column("Id").IntType().NotNull();
                t.Constraint("PK_a_left").PrimaryKey("Id");
                t.Column("Other").IntType();
                t.Constraint("FK_a_left_z_right_Other").ForeignKey("Other").References("z_right", "Id");
            });
            s.Table("z_right", t =>
            {
                t.Column("Id").IntType().NotNull();
                t.Constraint("PK_z_right").PrimaryKey("Id");
                t.Column("Other").IntType();
                t.Constraint("FK_z_right_a_left_Other").ForeignKey("Other").References("a_left", "Id");
            });
        }));
        await using (var initial = await ApplyAsync(schema))
        {
            await ExecuteAsync(initial, "INSERT INTO a_left VALUES (1, NULL)");
            await ExecuteAsync(initial, "INSERT INTO z_right VALUES (2, 1)");
            await ExecuteAsync(initial, "UPDATE a_left SET Other = 2 WHERE Id = 1");
        }

        // Act
        await using var engine = await ApplyAsync(schema, SqlProvisioningMode.Verify);
        var left = await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, "DELETE FROM a_left"));
        var right = await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, "DELETE FROM z_right"));

        // Assert
        left.ConstraintName.ShouldBe("FK_z_right_a_left_Other");
        right.ConstraintName.ShouldBe("FK_a_left_z_right_Other");
        (await ValuesAsync(engine, "SELECT Other FROM a_left")).ShouldBe([2]);
        (await ValuesAsync(engine, "SELECT Other FROM z_right")).ShouldBe([1]);
        (await ValuesAsync(engine, revisions)).ShouldBe([schema.Compile().Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Named checks, unique indexes and changed referential actions survive reopen")]
    public async Task BuildAsync_ChangeReferentialAction_ShouldReplaceTheNamedConstraint()
    {
        // Arrange
        static SqlCompiledSchema Declare(CompiledSchemaReferentialAction update) =>
            new(SqlCompiledSchema.CurrentFormat, "app", true, [],
            [
                new("a_child", "dbo",
                    [new("id", DatabaseType.Int32, false), new("parent_id", DatabaseType.Int32, false),
                     new("qty", DatabaseType.Int32, false), new("email", DatabaseType.String, false)],
                    new("pk_child", ["id"]), [new("uq_email", ["email"], true)],
                    [new("fk_parent", CompiledSchemaConstraintKind.Reference, ["parent_id"], "z_parent", ["id"],
                         OnDelete: CompiledSchemaReferentialAction.Cascade, OnUpdate: update, ReferencedSchema: "dbo"),
                     new("ck_qty", CompiledSchemaConstraintKind.Check, ["qty"], null, [], new("qty > 0"))]),
                new("z_parent", "dbo", [new("id", DatabaseType.Int32, false)], new("pk_parent", ["id"]), [], [])
            ], []);
        var first = Declare(CompiledSchemaReferentialAction.NoAction);
        var second = Declare(CompiledSchemaReferentialAction.Cascade);
        await using (var engine = await ApplyDocumentAsync(first))
        {
            var orphan = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
                ExecuteAsync(engine, "INSERT INTO a_child VALUES (1, 99, 1, 'a')"));
            orphan.Table.ShouldBe("dbo.a_child");
            orphan.ConstraintName.ShouldBe("fk_parent");
            await ExecuteAsync(engine, "INSERT INTO z_parent VALUES (7)");
            await ExecuteAsync(engine, "INSERT INTO a_child VALUES (1, 7, 2, 'a')");
            await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, "UPDATE z_parent SET id = 8"));
        }

        // Act
        await using (var migrated = await ApplyDocumentAsync(second, first))
        { await ExecuteAsync(migrated, "UPDATE z_parent SET id = 8"); }

        // Assert
        await using var current = await ApplyDocumentAsync(second, first);
        (await ValuesAsync(current, revisions)).ShouldBe([first.Hash, second.Hash]);
        (await ValuesAsync(current, "SELECT parent_id FROM a_child")).ShouldBe([8]);
        var invalid = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
            ExecuteAsync(current, "INSERT INTO a_child VALUES (2, 8, 0, 'b')"));
        invalid.ConstraintName.ShouldBe("ck_qty");
        var duplicate = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
            ExecuteAsync(current, "INSERT INTO a_child VALUES (2, 8, 1, 'a')"));
        duplicate.ConstraintName.ShouldBe("uq_email");
        await Should.ThrowAsync<DatabaseObjectLockedException>(() =>
            ExecuteAsync(current, "ALTER TABLE a_child DROP CONSTRAINT fk_parent"));
        await ExecuteAsync(current, "DELETE FROM z_parent WHERE id = 8");
        (await ValuesAsync(current, "SELECT id FROM a_child")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A partial index can change order and predicate over a populated composite key")]
    public async Task BuildAsync_ReplacePartialIndex_ShouldKeepRowsAndEnforceNewPredicate()
    {
        // Arrange
        static SqlCompiledSchema Declare(string predicate, CompiledSchemaIndexKeyOrder order) =>
            new(SqlCompiledSchema.CurrentFormat, "app", true, [],
            [
                new("items", "dbo", [new("id", DatabaseType.Int32, false), new("part", DatabaseType.Int32, false),
                    new("code", DatabaseType.String, true)],
                    new("pk_parts", ["id", "part"]), [new("ix_code", ["code"], true, predicate, [order])], [])
            ], []);
        var first = Declare("part > 1", CompiledSchemaIndexKeyOrder.AscendingNullsLast);
        var second = Declare("part > 0", CompiledSchemaIndexKeyOrder.DescendingNullsFirst);
        await using (var seed = await ApplyDocumentAsync(first))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (7, 0, 'a'), (7, 1, 'a')"); }

        // Act
        await using (var migrated = await ApplyDocumentAsync(second, first)) { }
        await using var engine = await ApplyDocumentAsync(second, first);

        // Assert
        const string filter = " FROM COHESION_SCHEMA.INDEXES WHERE INDEX_NAME = 'ix_code'";
        (await ValuesAsync(engine, "SELECT DIRECTION" + filter)).ShouldBe(["DESC"]);
        (await ValuesAsync(engine, "SELECT NULL_PLACEMENT" + filter)).ShouldBe(["FIRST"]);
        (await ValuesAsync(engine, "SELECT part FROM items WHERE code = 'a' AND part > 0")).ShouldBe([1]);
        var duplicate = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
            ExecuteAsync(engine, "INSERT INTO items VALUES (8, 2, 'a')"));
        duplicate.ConstraintName.ShouldBe("ix_code");
        await ExecuteAsync(engine, "INSERT INTO items VALUES (8, 0, 'a')");
        (await ValuesAsync(engine, "SELECT COUNT(*) FROM items")).ShouldBe([3L]);
        (await ValuesAsync(engine, revisions)).ShouldBe([first.Hash, second.Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Retyping a predicate column rebuilds its partial unique index")]
    public async Task BuildAsync_ChangePredicateColumnType_ShouldRestoreFilteredUniqueness()
    {
        // Arrange
        static SqlCompiledSchema Declare(int length) => new(SqlCompiledSchema.CurrentFormat, "app", true, [],
            [new("items", "dbo", [new("k", DatabaseType.Int32, true),
                new("v", DatabaseType.String, true, MaxLength: length)], null, [new("uq", ["k"], true, "v = 'yes'")], [])], []);
        var source = Declare(20);
        var target = Declare(50);
        await using (var seed = await ApplyDocumentAsync(source))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (7, 'yes'), (7, 'no'), (NULL, 'yes'), (NULL, 'yes')"); }

        // Act
        await using (var migrated = await ApplyDocumentAsync(target, source)) { }
        await using var current = await ApplyDocumentAsync(target, source);

        // Assert
        (await ValuesAsync(current, "SELECT v FROM items WHERE k = 7 ORDER BY v")).ShouldBe(["no", "yes"]);
        var duplicate = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
            ExecuteAsync(current, "INSERT INTO items VALUES (7, 'yes')"));
        duplicate.ConstraintName.ShouldBe("uq");
        await ExecuteAsync(current, "INSERT INTO items VALUES (7, 'no'), (7, 'a value longer than twenty characters')");
        (await ValuesAsync(current, revisions)).ShouldBe([source.Hash, target.Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Columns named for built-ins and set operators keep their spelling and CHECK definitions")]
    public async Task BuildAsync_ReservedIdentifiers_ShouldRoundTripAndReapplyOnce()
    {
        // Arrange
        string[] names = ["rank", "current_date", "localtime", "localtimestamp", "position", "sign", "reverse", "ln", "exp",
            "concat_ws", "date_trunc", "gen_random_uuid", "char_length", "character_length", "strpos", "left", "right",
            "lpad", "rpad", "ceil", "log10", "union", "intersect", "except", "corresponding"];
        string[] keys = ["union", "intersect", "except", "corresponding"];
        string[] checks = ["\"union\" >= 0", "\"intersect\" >= 0", "\"except\" >= 0", "corresponding >= 0"];
        var document = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "app", false, [],
            [new("items", "dbo", names.Select(n => new CompiledSchemaColumn(n, DatabaseType.Int32, true)).ToArray(),
                null, [], keys.Select((key, i) => new CompiledSchemaConstraint("ck_" + key, CompiledSchemaConstraintKind.Check,
                    [key], null, [], new(checks[i]))).ToArray())], []);
        await using (var seed = await ApplyDocumentAsync(document))
        { await ExecuteAsync(seed, """INSERT INTO items ("rank", "union") VALUES (1, 2)"""); }

        // Act
        await using var current = await ApplyDocumentAsync(SqlCompiledSchemaSerializer.Deserialize(document.CanonicalDocument));

        // Assert
        (await ValuesAsync(current, columns)).ShouldBe(names);
        (await ValuesAsync(current, "SELECT CHECK_CLAUSE FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS"))
            .ShouldBe(checks, ignoreOrder: true);
        (await ValuesAsync(current, """SELECT "rank" FROM items WHERE "union" = 2""")).ShouldBe([1]);
        (await ValuesAsync(current, revisions)).ShouldBe([document.Hash]);
    }
}
