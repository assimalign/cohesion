using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should pair unnamed constraints by definition and resolve the parent key")]
    [InlineData("")]
    [InlineData("CONSTRAINT FK")]
    public async Task BuildAsync_UnnamedConstraints_ShouldMatchEachDefinitionOnce(string foreignKeyName)
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log => log.ChangeSet("setup").Sql($"""
                CREATE TABLE Parent (Id INT PRIMARY KEY, Code INT UNIQUE);
                CREATE TABLE Child (A INT CHECK (A > 0), CHECK (A > 0),
                    {foreignKeyName} FOREIGN KEY (A) REFERENCES Parent (Id))
                """));
            db.Schema(s =>
            {
                s.Table("Parent", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Column("Code").IntType();
                    t.Constraint("PK").PrimaryKey("Id");
                    t.Constraint("UQ").Unique("Code");
                });
                s.Table("Child", t =>
                {
                    t.Column("A").IntType();
                    t.Constraint("C1").Check("a > 0");
                    t.Constraint("C2").Check("A > 0");
                    t.Constraint("FK").ForeignKey("A").References("Parent", "Id");
                });
            });
        });

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(engine, outcomes)).ShouldBe(["Applied", "Checked"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should show an unpaired unnamed key by definition and honor explicit names")]
    [InlineData("PRIMARY KEY (B)", "PRIMARY KEY (B): only the change log produces it.\ntable dbo.T, constraint PK_T: only the schema declares it.")]
    [InlineData("CONSTRAINT PK_T PRIMARY KEY (B)", "constraint PK_T: the change log produces PRIMARY KEY (B), the schema declares PRIMARY KEY (A).")]
    [InlineData("CONSTRAINT Other PRIMARY KEY (A)", "constraint Other: only the change log produces it.\ntable dbo.T, constraint PK_T: only the schema declares it.")]
    public Task BuildAsync_UnmatchedKeys_ShouldExplainTheDifference(string key, string message)
        => CheckDifferenceAsync($"CREATE TABLE T (A INT NOT NULL, B INT NOT NULL, {key})", db => db.Schema(s => s.Table("T", t =>
        {
            t.Column("A").IntType().NotNull();
            t.Column("B").IntType().NotNull();
            t.Constraint("PK_T").PrimaryKey("A");
        })), "table dbo.T, " + message);

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should leave a second check unmatched when its only partner is taken")]
    [InlineData("CHECK (A > 0)")]
    [InlineData("CONSTRAINT C CHECK (A > 0)")]
    public Task BuildAsync_UnnamedCheck_ShouldNotStealAnotherMatch(string second)
        => CheckDifferenceAsync($"CREATE TABLE T (A INT, CHECK (A > 0), {second})", db => db.Schema(s => s.Table("T", t =>
        {
            t.Column("A").IntType();
            t.Constraint("C").Check("A > 0");
        })), "table dbo.T, CHECK (A > 0): only the change log produces it.");

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should preserve custom names that resemble generated names")]
    [InlineData("Check__0", "CHECK (A > 0)")]
    [InlineData("Check_Price_GT_last", "CHECK (A > 0)")]
    [InlineData("Unique_T_A_01", "UNIQUE (A)")]
    public Task BuildAsync_SimilarNames_ShouldStillRequireTheDeclaredName(string name, string constraint)
        => CheckDifferenceAsync($"CREATE TABLE T (A INT, CONSTRAINT {name} {constraint})", db => db.Schema(s => s.Table("T", t =>
        {
            t.Column("A").IntType();
            if (constraint.StartsWith("CHECK", System.StringComparison.Ordinal)) { t.Constraint("C").Check("A > 0"); }
            else { t.Constraint("C").Unique("A"); }
        })), $"table dbo.T, constraint {name}: only the change log produces it.\ntable dbo.T, constraint C: only the schema declares it.");

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should pair an unnamed constraint after renaming its column")]
    [InlineData("UNIQUE", "U")]
    [InlineData("CHECK (Old > 0)", "C")]
    [InlineData("REFERENCES Parent (Id)", "FK")]
    public async Task BuildAsync_RenamedColumn_ShouldMatchTheCurrentConstraint(string constraint, string name)
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log =>
            {
                log.ChangeSet("create").Sql($"""
                    CREATE TABLE Parent (Id INT CONSTRAINT PK PRIMARY KEY);
                    CREATE TABLE T (Id INT NOT NULL, Old INT {constraint})
                    """);
                log.ChangeSet("rename").Sql("ALTER TABLE T RENAME COLUMN Old TO A");
            });
            db.Schema(s =>
            {
                s.Table("Parent", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Constraint("PK").PrimaryKey("Id");
                });
                s.Table("T", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Column("A").IntType();
                    if (name == "U") { t.Constraint(name).Unique("A"); }
                    else if (name == "C") { t.Constraint(name).Check("A > 0"); }
                    else { t.Constraint(name).ForeignKey("A").References("Parent", "Id"); }
                });
            });
        });

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(engine, outcomes)).ShouldBe(["Applied", "Applied", "Checked"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should match developer names in the generated form by definition")]
    public async Task BuildAsync_GeneratedForm_ShouldMatchEvenWhenTheDeveloperChoseTheName()
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log => log.ChangeSet("create").Sql("""
                CREATE TABLE T (A INT, CONSTRAINT Unique_Email_1 UNIQUE (A), CONSTRAINT Check_Price_GT_0 CHECK (A > 0))
                """));
            db.Schema(s => s.Table("T", t =>
            {
                t.Column("A").IntType();
                t.Constraint("U").Unique("A");
                t.Constraint("C").Check("A > 0");
            }));
        });

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(engine, outcomes)).ShouldBe(["Applied", "Checked"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should recognize names from before a table rename")]
    public async Task BuildAsync_PreviousTableName_ShouldRecognizeGeneratedNames()
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log => log.ChangeSet("setup").Sql("""
                CREATE TABLE T (Id INT CONSTRAINT PrimaryKey_Old_T PRIMARY KEY,
                    A INT, B INT, CONSTRAINT Unique_Old_T_A_B_1 UNIQUE (A, B),
                    CONSTRAINT Check_Old_T__2 CHECK (A > 0))
                """));
            db.Schema(s => s.Table("T", t =>
            {
                t.Column("Id").IntType().NotNull();
                t.Column("A").IntType();
                t.Column("B").IntType();
                t.Constraint("PK").PrimaryKey("Id");
                t.Constraint("UQ").Unique("A", "B");
                t.Constraint("C").Check("A > 0");
            }));
        });

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(engine, outcomes)).ShouldBe(["Applied", "Checked"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should use the key name when two tables have that key name")]
    public Task BuildAsync_AmbiguousParentKey_ShouldKeepItsName()
        => CheckDifferenceAsync("""
            CREATE TABLE P (Id INT, CONSTRAINT PK PRIMARY KEY (Id));
            CREATE TABLE Q (Id INT, CONSTRAINT PK PRIMARY KEY (Id));
            CREATE TABLE T (A INT, CONSTRAINT FK FOREIGN KEY (A) REFERENCES P (Id) ON DELETE CASCADE)
            """, db => db.Schema(s =>
            {
                foreach (string parent in new[] { "P", "Q" })
                {
                    s.Table(parent, t =>
                    {
                        t.Column("Id").IntType().NotNull();
                        t.Constraint("PK").PrimaryKey("Id");
                    });
                }
                s.Table("T", t =>
                {
                    t.Column("A").IntType();
                    t.Constraint("FK").ForeignKey("A").References("P", "Id");
                });
            }), "table dbo.T, constraint FK: the change log produces FOREIGN KEY (A) REFERENCES dbo.PK ON UPDATE NO ACTION ON DELETE CASCADE, " +
                "the schema declares FOREIGN KEY (A) REFERENCES dbo.PK ON UPDATE NO ACTION ON DELETE NO ACTION.");
}
