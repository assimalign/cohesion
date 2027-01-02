using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private const string generatedColumn = "INT GENERATED ALWAYS AS (Id * 2) STORED";

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should ignore dependencies of an omitted SQL-only column")]
    [InlineData(generatedColumn, "CREATE INDEX IX_A ON T (A)")]
    [InlineData(generatedColumn, "CREATE INDEX IX ON T (Id) INCLUDE (A)")]
    [InlineData(generatedColumn, "CREATE INDEX IX ON T (Id) WHERE dbo.T.A > 0")]
    [InlineData(generatedColumn + ", CONSTRAINT C CHECK (A > 0)", "")]
    [InlineData(generatedColumn + ", CONSTRAINT U UNIQUE (A)", "")]
    [InlineData("INT[], CONSTRAINT C CHECK (A IS NOT NULL)", "")]
    [InlineData(generatedColumn + ", CONSTRAINT FK FOREIGN KEY (A) REFERENCES T (Id)", "")]
    [InlineData(generatedColumn + ", CONSTRAINT U UNIQUE (A), CONSTRAINT FK FOREIGN KEY (Id) REFERENCES T (A)", "")]
    public async Task BuildAsync_OmittedColumn_ShouldIgnoreKeysChecksAndIndexesThatUseIt(string column, string index)
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log => log.ChangeSet("setup").Sql($"CREATE TABLE T (Id INT CONSTRAINT PK PRIMARY KEY, A {column}); {index}"));
            db.Schema(s => s.Table("T", t =>
            {
                t.Column("Id").IntType().NotNull();
                t.Constraint("PK").PrimaryKey("Id");
            }));
        });

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(engine, outcomes)).ShouldBe(["Applied", "Checked"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should describe a SQL-only column or default when the declaration replaces it")]
    [InlineData(generatedColumn, "GENERATED AS Id * 2", "ordinary column")]
    [InlineData("INT[]", "INTEGER[]", "INTEGER")]
    [InlineData("GEOMETRY", "GEOMETRY", "INTEGER")]
    [InlineData("GEOGRAPHY", "GEOGRAPHY", "INTEGER")]
    [InlineData("INT DEFAULT (1 + 2)", "DEFAULT 1 + 2", "DEFAULT 5")]
    public Task BuildAsync_ReplacedColumn_ShouldShowWhatTheLogProduces(string column, string actual, string expected)
        => CheckDifferenceAsync($"CREATE TABLE T (Id INT, A {column})", db => db.Schema(s => s.Table("T", t =>
        {
            t.Column("Id").IntType();
            var a = t.Column("A").IntType();
            if (expected == "DEFAULT 5") { a.Default(5); }
        })), $"table dbo.T, column A: the change log produces {actual}, the schema declares {expected}.");

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should compare an index with a declared namesake even on an omitted column")]
    [InlineData("GEOMETRY(POINT,0)", "USING SPATIAL(A) WITH (xmin=0,ymin=0,xmax=100,ymax=100)", "SPATIAL (0 0, 100 100) (A)")]
    [InlineData(generatedColumn, "(A)", "(A)")]
    [InlineData(generatedColumn, "(Id) INCLUDE (A)", "(Id) INCLUDE (A)")]
    public Task BuildAsync_ReplacedIndex_ShouldShowBothDefinitions(string column, string index, string actual)
        => CheckDifferenceAsync($"CREATE TABLE T (Id INT, A {column}); CREATE INDEX IX ON T {index}", db => db.Schema(s => s.Table("T", t =>
        {
            t.Column("Id").IntType();
            t.Index("IX").BTree("Id");
        })), $"table dbo.T, index IX: the change log produces {actual}, the schema declares (Id).");

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should show the index definition when uniqueness also changes")]
    [InlineData("GEOMETRY(POINT,0)", "INDEX IX ON T USING SPATIAL(A) WITH (xmin=0,ymin=0,xmax=100,ymax=100)",
        "SPATIAL (0 0, 100 100) (A)", "UNIQUE (Id)")]
    [InlineData(generatedColumn, "UNIQUE INDEX IX ON T (A)", "UNIQUE (A)", "(Id)")]
    public Task BuildAsync_IndexUniqueness_ShouldStillMatchTheIndexName(string column, string index, string actual, string expected)
        => CheckDifferenceAsync($"CREATE TABLE T (Id INT, A {column}); CREATE {index}", db => db.Schema(s => s.Table("T", t =>
        {
            t.Column("Id").IntType();
            var declared = t.Index("IX").BTree("Id");
            if (expected == "UNIQUE (Id)") { declared.Unique(); }
        })), $"table dbo.T, index IX: the change log produces {actual}, the schema declares {expected}.");

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should ignore a foreign key when all possible targets use omitted columns")]
    public async Task BuildAsync_OmittedKeyTargets_ShouldIgnoreTheForeignKey()
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log => log.ChangeSet("setup").Sql($"""
                CREATE TABLE P (Id INT, A {generatedColumn}, CONSTRAINT U UNIQUE (A));
                CREATE TABLE Q (Id INT, A {generatedColumn}, CONSTRAINT U UNIQUE (A));
                CREATE TABLE T (Id INT CONSTRAINT FK REFERENCES P (A))
                """));
            db.Schema(s =>
            {
                foreach (string table in new[] { "P", "Q", "T" })
                { s.Table(table, t => t.Column("Id").IntType()); }
            });
        });

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(engine, outcomes)).ShouldBe(["Applied", "Checked"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should find an omitted quoted column in a check and an index predicate")]
    public async Task BuildAsync_QuotedColumn_ShouldRecognizeTheNameWithoutCase()
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log => log.ChangeSet("create").Sql("""
                CREATE TABLE T (Id INT, "Twice Id" INT GENERATED ALWAYS AS (Id * 2) STORED,
                    CONSTRAINT C CHECK ("twice id" > 0));
                CREATE INDEX IX ON T (Id) WHERE Id < "TWICE ID"
                """));
            db.Schema(s => s.Table("T", t => t.Column("Id").IntType()));
        });

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(engine, outcomes)).ShouldBe(["Applied", "Checked"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should count a check calling a function named like an omitted column")]
    public Task BuildAsync_FunctionInCheck_ShouldStillCountTheConstraint()
        => CheckDifferenceAsync("""
            CREATE FUNCTION positive(n INT) RETURNS BOOLEAN IMMUTABLE RETURN n > 0;
            CREATE TABLE T (Id INT, Positive INT[], CONSTRAINT C CHECK (positive(Id)))
            """, db => db.Schema(s => s.Table("T", t => t.Column("Id").IntType())),
            "table dbo.T, constraint C: only the change log produces it.");

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should count an index with the omitted column name inside a string")]
    public Task BuildAsync_LiteralInPredicate_ShouldStillCountTheIndex()
        => CheckDifferenceAsync("CREATE TABLE T (Id TEXT, A INT[]); CREATE INDEX IX ON T (Id) WHERE Id = 'A'", db =>
            db.Schema(s => s.Table("T", t => t.Column("Id").TextType())),
            "table dbo.T, index IX: only the change log produces it.");

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should distinguish a quoted value from a reference to an omitted column")]
    public Task BuildAsync_LiteralInCheck_ShouldStillCountTheConstraint()
        => CheckDifferenceAsync("CREATE TABLE T (Id TEXT, A INT[], CONSTRAINT C CHECK (Id <> 'A'))", db =>
            db.Schema(s => s.Table("T", t => t.Column("Id").TextType())),
            "table dbo.T, constraint C: only the change log produces it.");
}
