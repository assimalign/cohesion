using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private async Task CheckDifferenceAsync(string sql, Action<SqlDatabaseBuilder> declare, string expected,
        CancellationToken token = default)
    {
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Script("before", "CREATE TABLE Earlier (Id INT)");
            db.ChangeLog(log => log.ChangeSet("setup").Sql(sql));
            declare(db);
        });
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync(token));
        failure.Diagnostics[0].Code.ShouldBe("CS03101");
        failure.Message.ShouldBe(logFailure + expected);
        await CheckUntouchedAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should identify a missing or extra object before any script runs")]
    [InlineData("SELECT 1", "table dbo.Users: only the schema declares it.")]
    [InlineData("CREATE TABLE Users (Id INT); CREATE TABLE Guests (Id INT)", "table dbo.Guests: only the change log produces it.")]
    [InlineData("CREATE TABLE Users (Id INT, Age INT)", "table dbo.Users, column Age: only the change log produces it.")]
    [InlineData("CREATE TABLE Users (Id INT); CREATE SCHEMA Sales", "schema Sales: only the change log produces it.")]
    [InlineData("CREATE TABLE Users (Id INT); CREATE INDEX IX ON Users (Id)", "table dbo.Users, index IX: only the change log produces it.")]
    public Task BuildAsync_CheckMissingOrExtraObject_ShouldNameTheSideThatHasIt(string sql, string expected)
        => CheckDifferenceAsync(sql, db => db.Schema(s => s.Table("Users", t => t.Column("Id").IntType())), expected);

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should show both definitions of a column")]
    [InlineData("Id BIGINT", "Id", "BIGINT", "INTEGER")]
    [InlineData("FullName VARCHAR(50)", "FullName", "CHARACTER VARYING(50)", "CHARACTER VARYING(100)")]
    [InlineData("Age INT NOT NULL", "Age", "NOT NULL", "NULL")]
    [InlineData("Label TEXT DEFAULT 'O''neil'", "Label", "DEFAULT 'O''neil'", "DEFAULT 'O''Neil'")]
    [InlineData("Label TEXT", "Label", "no default", "DEFAULT 'O''Neil'")]
    public Task BuildAsync_CheckColumn_ShouldDescribeTheDifference(string column, string name, string actual, string expected)
    {
        // Arrange
        var sql = new[] { "Id INT", "FullName VARCHAR(100)", "Age INT", "Label TEXT DEFAULT 'O''Neil'" }
            .Select(text => text.StartsWith(name + " ", StringComparison.Ordinal) ? column : text);

        // Act and assert
        return CheckDifferenceAsync($"CREATE TABLE Users ({string.Join(", ", sql)})", db => db.Schema(s => s.Table("Users", t =>
        {
            t.Column("Id").IntType();
            t.Column("FullName").VarcharType(100);
            t.Column("Age").IntType();
            t.Column("Label").TextType().Default("O'Neil");
        })), $"table dbo.Users, column {name}: the change log produces {actual}, the schema declares {expected}.");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should compare binary column lengths")]
    public Task BuildAsync_BinaryLength_ShouldDescribeBothLimits()
        => CheckDifferenceAsync("CREATE TABLE T (A VARBINARY(16))", db => db.Schema(s =>
            s.Table("T", t => t.Column("A").VarbinaryType(32))),
            "table dbo.T, column A: the change log produces BINARY VARYING(16), the schema declares BINARY VARYING(32).");

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should show both definitions of a constraint")]
    [InlineData("PRIMARY KEY (B)", "PRIMARY KEY (A)")]
    [InlineData("UNIQUE (B, A)", "UNIQUE (A, B)")]
    [InlineData("CHECK (Label = 'a')", "CHECK (Label = 'A')")]
    public Task BuildAsync_CheckConstraint_ShouldDescribeTheDifference(string actual, string expected)
        => CheckDifferenceAsync($"CREATE TABLE Users (A INT NOT NULL, B INT NOT NULL, Label TEXT, CONSTRAINT C {actual})",
            db => db.Schema(s => s.Table("Users", t =>
            {
                t.Column("A").IntType().NotNull();
                t.Column("B").IntType().NotNull();
                t.Column("Label").TextType();
                if (expected.StartsWith("PRIMARY", StringComparison.Ordinal)) { t.Constraint("C").PrimaryKey("A"); }
                else if (expected.StartsWith("UNIQUE", StringComparison.Ordinal)) { t.Constraint("C").Unique("A", "B"); }
                else { t.Constraint("C").Check("Label = 'A'"); }
            })), $"table dbo.Users, constraint C: the change log produces {actual}, the schema declares {expected}.");

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should identify a different foreign key target or action")]
    [InlineData("Code", "NO ACTION", "NO ACTION")]
    [InlineData("Id", "CASCADE", "NO ACTION")]
    [InlineData("Id", "NO ACTION", "SET NULL")]
    public Task BuildAsync_CheckForeignKey_ShouldNameTheTargetAndActions(string target, string update, string delete)
        => CheckDifferenceAsync($"""
            CREATE TABLE Parents (Id INT, Code INT, CONSTRAINT PK PRIMARY KEY (Id), CONSTRAINT UQ UNIQUE (Code));
            CREATE TABLE Users (A INT, CONSTRAINT FK FOREIGN KEY (A) REFERENCES Parents ({target}) ON UPDATE {update} ON DELETE {delete})
            """, db => db.Schema(s =>
            {
                s.Table("Parents", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Column("Code").IntType();
                    t.Constraint("PK").PrimaryKey("Id");
                    t.Constraint("UQ").Unique("Code");
                });
                s.Table("Users", t =>
                {
                    t.Column("A").IntType();
                    t.Constraint("FK").ForeignKey("A").References("Parents", "Id");
                });
            }), $"table dbo.Users, constraint FK: the change log produces FOREIGN KEY (A) REFERENCES dbo.Parents ({target}) ON UPDATE {update} ON DELETE {delete}, " +
                "the schema declares FOREIGN KEY (A) REFERENCES dbo.Parents (Id) ON UPDATE NO ACTION ON DELETE NO ACTION.");

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should show both index definitions including orders, included columns and filter")]
    [InlineData("(B, A DESC) INCLUDE (C) WHERE A > 0")]
    [InlineData("(A, B) INCLUDE (C) WHERE A > 0")]
    [InlineData("(A, B DESC NULLS FIRST) INCLUDE (C) WHERE A > 0")]
    [InlineData("(A, B DESC) INCLUDE (C) WHERE A > 1")]
    [InlineData("(A, B DESC) INCLUDE (D) WHERE A > 0")]
    public Task BuildAsync_CheckIndex_ShouldDescribeTheDifference(string actual)
        => CheckDifferenceAsync($"CREATE TABLE Users (A INT, B INT, C INT, D INT); CREATE INDEX IX ON Users {actual}",
            db => db.Schema(s => s.Table("Users", t =>
            {
                foreach (string column in new[] { "A", "B", "C", "D" }) { t.Column(column).IntType(); }
                t.Index("IX").BTree("A", "B").Descending("B").Include("C").Where("A > 0");
            })), $"table dbo.Users, index IX: the change log produces {actual}, the schema declares (A, B DESC) INCLUDE (C) WHERE A > 0.");

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should show both full-text analyzers")]
    public Task BuildAsync_CheckFullText_ShouldNameTheAnalyzers()
        => CheckDifferenceAsync("CREATE TABLE Users (Bio TEXT); CREATE INDEX IX ON Users USING FULLTEXT (Bio) WITH (config = 'simple')",
            db => db.Schema(s => s.Table("Users", t =>
            {
                t.Column("Bio").TextType();
                t.Index("IX").FullText("Bio");
            })), "table dbo.Users, index IX: the change log produces FULLTEXT (simple) (Bio), the schema declares FULLTEXT (english) (Bio).");

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should check only domains named by the declaration")]
    [InlineData("CREATE DOMAIN price AS DECIMAL(8,2)", "domain price: the change log produces NUMERIC(8, 2), the schema declares NUMERIC(9, 2).")]
    [InlineData("CREATE DOMAIN cost AS DECIMAL(9,2)", "domain price: only the schema declares it.")]
    public Task BuildAsync_CheckDomain_ShouldNameTheDifference(string sql, string expected)
        => CheckDifferenceAsync(sql, db => db.Domain("price").DecimalType(9, 2), expected);

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should report ten differences and count all remaining differences")]
    public Task BuildAsync_CheckManyColumns_ShouldLimitDetails()
        => CheckDifferenceAsync("CREATE TABLE Users (Id INT)", db => db.Schema(s => s.Table("Users", t =>
        {
            t.Column("Id").IntType();
            foreach (char name in "ABCDEFGHIJKL") { t.Column(name.ToString()).IntType(); }
        })), string.Join("\n", "ABCDEFGHIJ".Select(name => $"table dbo.Users, column {name}: only the schema declares it.")) +
            "\n2 more differences.");
}
