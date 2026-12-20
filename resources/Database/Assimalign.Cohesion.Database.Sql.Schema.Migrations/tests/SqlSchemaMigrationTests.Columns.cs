using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Supported ALTER COLUMN shapes preserve or rewrite existing data")]
    [InlineData("VARCHAR(8)", "VARCHAR(12)", "'text'", "text")]
    [InlineData("VARCHAR(8)", "VARCHAR(4)", "'text'", "text")]
    [InlineData("CHAR(4)", "CHAR(6)", "'ab'", "ab    ")]
    [InlineData("DECIMAL(8,2)", "DECIMAL(10,2)", "1.23", "1.23")]
    [InlineData("DECIMAL(8,3)", "DECIMAL(8,2)", "1.234", "1.23")]
    [InlineData("INT", "TEXT", "42", "42")]
    [InlineData("REAL", "DOUBLE", "2.5", "2.5")]
    public async Task BuildAsync_ChangeType_ShouldConvertExistingRow(string from, string to, string value, string expected)
    {
        // Arrange
        static SqlSchema Column(string type) => SqlSchema.Create("app", s =>
        {
            s.AllowDestructiveChanges();
            if (type.StartsWith("DECIMAL", StringComparison.Ordinal))
            { s.Table<Amount>("items", t => t.Column(x => x.Val, type)); }
            else if (type == "INT") { s.Table<Number>("items", t => t.Column(x => x.Val)); }
            else if (type == "REAL") { s.Table<SingleRow>("items", t => t.Column(x => x.Val)); }
            else if (type == "DOUBLE") { s.Table<DoubleRow>("items", t => t.Column(x => x.Val)); }
            else { s.Table<Label>("items", t => t.Column(x => x.Val, type)); }
        });
        await using (var seed = await ApplyAsync(Column(from)))
        { await ExecuteAsync(seed, $"INSERT INTO items (Val) VALUES ({value})"); }

        // Act
        await using var upgraded = await ApplyAsync(Column(to));

        // Assert
        var stored = (await ValuesAsync(upgraded, "SELECT Val FROM items")).ShouldHaveSingleItem();
        Convert.ToString(stored, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A type, default and nullability change uses the shared ALTER sequence")]
    public async Task BuildAsync_ChangeDefaultTypeAndNullability_ShouldRewriteThenApplyNewDefault()
    {
        // Arrange
        var before = SqlSchema.Create("app", s => s.Table<Required>("items", t =>
        {
            t.Key(x => x.Id);
            t.Default(x => x.Val, 7);
        }));
        var after = SqlSchema.Create("app", s =>
        {
            s.AllowDestructiveChanges();
            s.Table<NullableWide>("items", t =>
            {
                t.Key(x => x.Id);
                t.Default(x => x.Val, 8L);
            });
        });
        await using (var seed = await ApplyAsync(before))
        { await ExecuteAsync(seed, "INSERT INTO items (Id) VALUES (1)"); }

        // Act
        await using var engine = await ApplyAsync(after);
        await ExecuteAsync(engine, "INSERT INTO items (Id) VALUES (2)");
        await ExecuteAsync(engine, "INSERT INTO items (Id, Val) VALUES (3, NULL)");

        // Assert
        (await ValuesAsync(engine, "SELECT Val FROM items ORDER BY Id")).ShouldBe([7L, 8L, null]);
    }

    private sealed record Amount(decimal Val);
    private sealed record Number(int Val);
    private sealed record Label(string Val);
    private sealed record SingleRow(float Val);
    private sealed record DoubleRow(double Val);
    private sealed record Required(int Id, int Val);
    private sealed record NullableWide(int Id, long? Val);
}
