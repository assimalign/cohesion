using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Typed and SQL defaults populate omitted columns through the wire")]
    public async Task BuildAsync_WithTypedAndSqlDefaults_ShouldProvisionValuesOverWire()
    {
        // Arrange
        var day = new DateOnly(2026, 1, 1);
        var time = new TimeOnly(12, 34, 56).Add(TimeSpan.FromTicks(1234567));
        var placed = day.ToDateTime(time);
        var offset = new DateTimeOffset(placed, TimeSpan.FromHours(-5));
        var duration = TimeSpan.FromDays(-2) - TimeSpan.FromTicks(1234567);
        var token = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        SqlSchema schema = SqlSchema.Create("app", db => db.Schema(declaration => declaration.Table("orders", table =>
        {
            table.Column("Id").IntType().NotNull();
            table.Constraint("PK_orders").PrimaryKey("Id");
            table.Column("Quantity").IntType().NotNull().Default(-7);
            table.Column("Amount").DecimalType().NotNull().Default(-1.2500m);
            table.Column("Active").BooleanType().NotNull().Default(true);
            table.Column("Status").TextType().Default("it's pending");
            table.Column("Code").CharType(1).NotNull().Default('\'');
            table.Column("Day").DateType().NotNull().Default(day);
            table.Column("Time").TimeType().NotNull().Default(time);
            table.Column("Placed").TimestampType().NotNull().Default(placed);
            table.Column("Offset").TimestamptzType().NotNull().Default(offset);
            table.Column("Duration").IntervalType().NotNull().Default(duration);
            table.Column("Token").UuidType().NotNull().Default(token);
            table.Column("State").IntType().NotNull().Default(OrderState.Pending);
            table.Column("Payload").BlobType().Default(new byte[] { 0, 0x7f, 0x80, 0xff });
            table.Column("Note").TextType().Default((string?)null);
            table.Column("RawDay").DateType().NotNull().DefaultSql("'2026-01-02'");
        })));
        await using (var initial = await ApplyAsync(schema)) { }
        await using var engine = await ApplyAsync(schema, SqlProvisioningMode.Verify);
        await using var listener = new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions { Listener = listener });
        await server.StartAsync(CancellationToken.None);
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings
            {
                Database = "app",
                Principal = "typed-default-tests",
                EndPoint = listener.EndPoint,
            },
            ConnectionFactory = listener.CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(CancellationToken.None);

        // Act
        await connection.ExecuteAsync("INSERT INTO orders (Id) VALUES (1)", cancellationToken: CancellationToken.None);
        var row = (await connection.QueryAsync("SELECT * FROM orders", cancellationToken: CancellationToken.None)).ShouldHaveSingleItem();

        // Assert
        row["Quantity"].ShouldBe(-7);
        row["Amount"].ShouldBe(-1.2500m);
        row["Active"].ShouldBe(true);
        row["Status"].ShouldBe("it's pending");
        row["Code"].ShouldBe("'");
        row["Day"].ShouldBe(day);
        row["Time"].ShouldBe(time);
        row["Placed"].ShouldBe(placed);
        row["Offset"].ShouldBe(offset);
        row["Duration"].ShouldBe(duration);
        row["Token"].ShouldBe(token);
        row["State"].ShouldBe((int)OrderState.Pending);
        row["Payload"].ShouldBeOfType<byte[]>().ShouldBe(new byte[] { 0, 0x7f, 0x80, 0xff });
        row["Note"].ShouldBeNull();
        row["RawDay"].ShouldBe(new DateOnly(2026, 1, 2));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - DEFAULT preserves DDL rounding, character and domain conversion")]
    [InlineData(false, "'abc   '", "9.994", "abc", "9.99")]
    [InlineData(true, "'😀xy '", "'-9.994'", "😀xy", "-9.99")]
    [InlineData(false, "'a'", "0.123456789012345678901234567895", "a", "0.12")]
    [InlineData(true, "'abc'", "1.245e0", "abc", "1.25")]
    [InlineData(true, "'abc'", "'-1.245'", "abc", "-1.25")]
    public async Task BuildAsync_WithBoundedDefault_ShouldMatchDdlValues(bool useDomains, string codeLiteral,
        string amountLiteral, string expectedCode, string expectedAmount)
    {
        // Arrange
        string codeType = useDomains ? "short_code" : "VARCHAR(3)";
        string amountType = useDomains ? "bounded_price" : "NUMERIC(3, 2)";
        var builder = Builder();
        builder.Types.Add(SqlType.CreateDomain("short_code", SqlType.VarChar(3)));
        builder.Types.Add(SqlType.CreateDomain("bounded_price", SqlType.Decimal(3, 2)));
        builder.AddDatabase(SqlSchema.Create("app", db => db.Schema(declaration => declaration.Table("orders", table =>
        {
            table.Column("Id").IntType().NotNull();
            var code = table.Column("Code").DefaultSql(codeLiteral);
            var amount = table.Column("Amount").NotNull().DefaultSql(amountLiteral);
            if (useDomains) { code.CustomType(codeType); amount.CustomType(amountType); }
            else { code.VarcharType(3); amount.DecimalType(3, 2); }
        }))));

        // Act
        await using var engine = await builder.BuildAsync();
        await ExecuteAsync(engine, $"CREATE TABLE direct_defaults (Id INT NOT NULL, Code {codeType} DEFAULT {codeLiteral}, " +
            $"Amount {amountType} NOT NULL DEFAULT {amountLiteral})");
        await ExecuteAsync(engine, "INSERT INTO orders (Id) VALUES (1)");
        await ExecuteAsync(engine, "INSERT INTO direct_defaults (Id) VALUES (1)");

        // Assert
        foreach (string name in new[] { "orders", "direct_defaults" })
        {
            (await ValuesAsync(engine, $"SELECT Code FROM {name}")).ShouldBe([expectedCode]);
            (await ValuesAsync(engine, $"SELECT Amount FROM {name}")).ShouldBe([decimal.Parse(expectedAmount, CultureInfo.InvariantCulture)]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Binary backfill and later inserts own independent values")]
    public async Task BuildAsync_BinaryBackfill_ShouldIsolateStoredAndInsertedValues()
    {
        // Arrange
        var initial = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        await using (var engine = await ApplyAsync(initial))
        { await ExecuteAsync(engine, "INSERT INTO items (Id) VALUES (1)"); }
        byte[] declared = [1, 128, 255];
        var desired = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Payload").BlobType().Default(declared);
        })));

        // Act
        await using var migrated = await ApplyAsync(desired);
        declared[0] = 42;
        var materialized = (await ValuesAsync(migrated, "SELECT Payload FROM items")).ShouldHaveSingleItem();
        materialized.ShouldBeOfType<byte[]>()[0] = 43;
        await ExecuteAsync(migrated, "INSERT INTO items (Id) VALUES (2)");

        // Assert
        var values = await ValuesAsync(migrated, "SELECT Payload FROM items ORDER BY Id");
        values.Count.ShouldBe(2);
        foreach (var value in values) { value.ShouldBeOfType<byte[]>().ShouldBe(new byte[] { 1, 128, 255 }); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Changed and dropped defaults keep missing values frozen")]
    public async Task BuildAsync_DefaultChanges_ShouldKeepValuesAcrossReopenAndRewrite()
    {
        // Arrange
        static SqlSchema Declare(bool added, string? value) => SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(s =>
            {
                s.Table("items", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Constraint("PK_items").PrimaryKey("Id");
                    if (added) { t.Column("Note").TextType().Default(value); }
                });
            });
        });
        var empty = Declare(false, null);
        var added = Declare(true, "old");
        var changed = Declare(true, "new");
        var dropped = Declare(true, null);
        await using (var engine = await ApplyAsync(empty))
        { await ExecuteAsync(engine, "INSERT INTO items (Id) VALUES (1)"); }

        // Act
        await using (var engine = await ApplyAsync(added))
        { await ExecuteAsync(engine, "INSERT INTO items (Id, Note) VALUES (2, NULL)"); }
        await using (var engine = await ApplyAsync(changed))
        { await ExecuteAsync(engine, "INSERT INTO items (Id) VALUES (3)"); }
        await using (var engine = await ApplyAsync(dropped))
        {
            await ExecuteAsync(engine, "INSERT INTO items (Id) VALUES (4)");
            var database = await engine.OpenDatabaseAsync("app");
            await database.RewriteTableAsync("dbo", "items");
        }

        // Assert
        await using var verified = await ApplyAsync(dropped, SqlProvisioningMode.Verify);
        (await ValuesAsync(verified, "SELECT Note FROM items ORDER BY Id")).ShouldBe(["old", null, "new", null]);
        (await ValuesAsync(verified, revisions)).ShouldBe(
            [empty.Compile().Hash, added.Compile().Hash, changed.Compile().Hash, dropped.Compile().Hash]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A CLR enum keeps numeric storage over built-in types and a native domain")]
    [InlineData("INTEGER")]
    [InlineData("status_code")]
    public async Task BuildAsync_EnumDefault_ShouldPreserveNumericStorage(string type)
    {
        // Arrange
        var declaration = SqlSchema.Create("app", db => db.Schema(s => s.Table("orders", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_orders").PrimaryKey("Id");
            var state = t.Column("State").NotNull().Default(OrderState.Pending);
            if (type == "INTEGER") { state.IntType(); }
            else { state.CustomType(type); }
        })));
        var builder = Builder();
        builder.Types.Add(SqlType.CreateDomain("status_code", SqlType.Integer));
        builder.AddDatabase(declaration);

        // Act
        await using var engine = await builder.BuildAsync();
        await ExecuteAsync(engine, "INSERT INTO orders (Id) VALUES (1)");

        // Assert
        (await ValuesAsync(engine, "SELECT State FROM orders")).ShouldBe([(int)OrderState.Pending]);
        (await ValuesAsync(engine, revisions)).ShouldBe([declaration.Compile().Hash]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - An invalid literal cannot publish a table or record a transition")]
    [InlineData("BINARY(2)", "'plain'")]
    [InlineData("BINARY(2)", "'\\x0'")]
    [InlineData("BINARY(2)", "'\\xGG'")]
    [InlineData("BINARY(2)", "'\\x00 01'")]
    [InlineData("BINARY(2)", "'\\x000102'")]
    [InlineData("INT", "'oops'")]
    [InlineData("INT", "2147483648")]
    [InlineData("VARCHAR(3)", "'abcd'")]
    [InlineData("NUMERIC(3, 2)", "9.995")]
    [InlineData("NUMERIC(3, 2)", "'1e1'")]
    public async Task BuildAsync_InvalidDefault_ShouldLeaveTheDocumentUnapplied(string type, string literal)
    {
        // Arrange
        var source = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        await using (var engine = await ApplyAsync(source)) { }
        var desired = SqlSchema.Create("app", db => db.Schema(s =>
        {
            s.Table("items", t =>
            {
                t.Column("Id").IntType().NotNull();
                t.Constraint("PK_items").PrimaryKey("Id");
            });
            s.Table("orders", t =>
            {
                t.Column("Id").IntType().NotNull();
                t.Constraint("PK_orders").PrimaryKey("Id");
                switch (type)
                {
                    case "BINARY(2)": t.Column("Payload").VarbinaryType(2).DefaultSql(literal); break;
                    case "INT": t.Column("Quantity").IntType().NotNull().DefaultSql(literal); break;
                    case "VARCHAR(3)": t.Column("Status").VarcharType(3).DefaultSql(literal); break;
                    default: t.Column("Amount").DecimalType(3, 2).NotNull().DefaultSql(literal); break;
                }
            });
        }));

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(() => ApplyAsync(desired));

        // Assert
        refused.Diagnostics.ShouldNotBeEmpty();
        await using var opened = await Builder().BuildAsync();
        (await ValuesAsync(opened, tables)).ShouldNotContain("orders");
        (await ValuesAsync(opened, revisions)).ShouldBe([source.Compile().Hash]);
    }

    private enum OrderState { Pending = 7 }
}
