using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - TYPE rebuilds an application index and preserves its owner on restart")]
    [InlineData(false, single)]
    [InlineData(false, composite)]
    [InlineData(false, unique)]
    [InlineData(true, single)]
    [InlineData(true, composite)]
    [InlineData(true, unique)]
    public async Task BuildAsync_ChangeIndexedType_ShouldRebuildAdhocIndex(bool numeric, string ddl)
    {
        // Arrange
        var source = numeric ? IndexedAmounts<decimal>("DECIMAL(8,2)") : IndexedAmounts<int>();
        var target = numeric ? IndexedAmounts<decimal>("DECIMAL(8,1)") : IndexedAmounts<long>();
        await using (var seed = await ApplyAsync(source))
        {
            await ExecuteAsync(seed, numeric
                ? "INSERT INTO items VALUES (1, 7, 2.40), (2, 7, 1.96), (3, 8, 4.30)"
                : "INSERT INTO items VALUES (1, 7, 2), (2, 7, 1), (3, 8, 4)");
            await ExecuteAsync(seed, ddl);
        }

        // Act
        await using (var upgraded = await ApplyAsync(target)) { }
        await using var current = await ApplyAsync(target, SqlProvisioningMode.Verify);

        // Assert
        (await ValuesAsync(current, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
        (await ValuesAsync(current, localIndexOwner)).ShouldBe(["Adhoc"]);
        var values = await ValuesAsync(current, "SELECT Amount FROM items ORDER BY Id");
        if (numeric) { values.ShouldBe([2.4m, 2.0m, 4.3m]); }
        else { values.ShouldBe([2L, 1L, 4L]); }
        var matches = await ValuesAsync(current, "SELECT Id FROM items WHERE Bucket = 7 AND Amount >= 2 ORDER BY Id");
        if (numeric) { matches.ShouldBe([1, 2]); }
        else { matches.ShouldBe([1]); }
        if (ddl == unique)
        {
            var violation = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
                ExecuteAsync(current, "INSERT INTO items SELECT 4, Bucket, Amount FROM items WHERE Id = 1"));
            violation.ConstraintName.ShouldBe("local_ix");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A dependent application index blocks DROP COLUMN until repair")]
    [InlineData(single)]
    [InlineData(composite)]
    [InlineData(unique)]
    public async Task BuildAsync_DroppedIndexedColumn_ShouldKeepIndexUntilRepair(string ddl)
    {
        // Arrange
        var source = IndexedAmounts<int>();
        var target = WithoutAmount();
        await using (var seed = await ApplyAsync(source))
        {
            await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 7, 2)");
            await ExecuteAsync(seed, ddl);
        }

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ApplyAsync(target));

        // Assert
        failure.Message.ShouldContain("local_ix");
        await using (var repair = await Builder().BuildAsync())
        {
            (await ValuesAsync(repair, revisions)).ShouldBe([source.Compile().Hash]);
            (await ValuesAsync(repair, localIndexOwner)).ShouldBe(["Adhoc"]);
            (await ValuesAsync(repair, "SELECT Amount FROM items WHERE Id = 1")).ShouldBe([2]);
            await ExecuteAsync(repair, "DROP INDEX local_ix ON items");
        }
        await using var current = await ApplyAsync(target);
        (await ValuesAsync(current, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
        (await ValuesAsync(current, columns)).ShouldBe(["Id", "Bucket"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A predicate blocks TYPE until the application removes its partial index")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_ChangePredicateType_ShouldRequireDroppingAdhocIndex(bool numeric)
    {
        // Arrange
        var source = numeric ? IndexedAmounts<decimal>("DECIMAL(8,2)") : IndexedAmounts<int>();
        var target = numeric ? IndexedAmounts<decimal>("DECIMAL(8,1)") : IndexedAmounts<long>();
        await using (var seed = await ApplyAsync(source))
        {
            await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 7, 2)");
            await ExecuteAsync(seed, partial);
        }

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ApplyAsync(target));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03083");
        failure.Message.ShouldContain("local_ix");
        await using (var repair = await Builder().BuildAsync())
        {
            (await ValuesAsync(repair, revisions)).ShouldBe([source.Compile().Hash]);
            (await ValuesAsync(repair, localIndexOwner)).ShouldBe(["Adhoc"]);
            await ExecuteAsync(repair, "DROP INDEX local_ix ON items");
        }
        await using var resumed = await ApplyAsync(target);
        (await ValuesAsync(resumed, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
        var amounts = await ValuesAsync(resumed, "SELECT Amount FROM items");
        if (numeric) { amounts.ShouldBe([2.0m]); }
        else { amounts.ShouldBe([2L]); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - DROP COLUMN retires a partial index that reads the column")]
    public async Task BuildAsync_DropPredicateColumn_ShouldRetireAdhocIndex()
    {
        // Arrange
        var source = IndexedAmounts<int>();
        var target = WithoutAmount();
        await using (var seed = await ApplyAsync(source))
        {
            await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 7, 2)");
            await ExecuteAsync(seed, partial);
        }

        // Act
        await using (var upgraded = await ApplyAsync(target)) { }
        await using var current = await ApplyAsync(target, SqlProvisioningMode.Verify);

        // Assert
        (await ValuesAsync(current, indexes)).ShouldBeEmpty();
        (await ValuesAsync(current, localIndexOwner)).ShouldBeEmpty();
        (await ValuesAsync(current, columns)).ShouldBe(["Id", "Bucket"]);
        (await ValuesAsync(current, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
        await ExecuteAsync(current, "INSERT INTO items VALUES (2, 8)");
        (await ValuesAsync(current, "SELECT Bucket FROM items ORDER BY Id")).ShouldBe([7, 8]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A duplicate after rounding retains the unique index and the source record")]
    public async Task BuildAsync_RewriteViolatesAdhocUniqueIndex_ShouldKeepPreviousSchema()
    {
        // Arrange
        var source = IndexedAmounts<decimal>("DECIMAL(8,2)");
        var target = IndexedAmounts<decimal>("DECIMAL(8,1)");
        await using (var seed = await ApplyAsync(source))
        {
            await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 7, 2.04), (2, 7, 1.96)");
            await ExecuteAsync(seed, unique);
        }

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(target));

        // Assert
        failure.InnerException.ShouldBeOfType<SqlConstraintViolationException>().ConstraintName.ShouldBe("local_ix");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, revisions)).ShouldBe([source.Compile().Hash]);
        (await ValuesAsync(reopened, localIndexOwner)).ShouldBe(["Adhoc"]);
        (await ValuesAsync(reopened, "SELECT Amount FROM items ORDER BY Id")).ShouldBe([2.04m, 1.96m]);
    }

    private const string single = "CREATE INDEX local_ix ON items(Amount)";
    private const string composite = "CREATE INDEX local_ix ON items(Bucket, Amount)";
    private const string partial = "CREATE INDEX local_ix ON items(Bucket) WHERE Amount >= 2";
    private const string unique = "CREATE UNIQUE INDEX local_ix ON items(Amount)";
    private const string localIndexOwner = "SELECT OWNER FROM COHESION_SCHEMA.OBJECT_OWNERSHIP WHERE OBJECT_NAME = 'local_ix'";

    private static SqlSchema WithoutAmount() => SqlSchema.Create("app", db =>
    {
        db.AllowDestructiveChanges();
        db.Schema(declaration =>
        {
            declaration.Table("items", table =>
            {
                table.Column("Id").IntType().NotNull();
                table.Column("Bucket").IntType().NotNull();
            });
        });
    });

    private static SqlSchema IndexedAmounts<T>(string? type = null) => SqlSchema.Create("app", db =>
    {
        db.AllowDestructiveChanges();
        db.Schema(declaration =>
        {
            declaration.Table("items", table =>
            {
                table.Column("Id").IntType().NotNull();
                table.Column("Bucket").IntType().NotNull();
                var amount = table.Column("Amount").NotNull();
                if (type is not null) { amount.DecimalType(8, type == "DECIMAL(8,2)" ? 2 : 1); }
                else if (typeof(T) == typeof(long)) { amount.BigintType(); }
                else { amount.IntType(); }
            });
        });
    });
}
