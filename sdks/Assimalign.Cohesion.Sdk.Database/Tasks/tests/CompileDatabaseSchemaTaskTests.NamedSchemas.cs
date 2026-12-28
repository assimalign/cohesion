using System.IO;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Schema;

using Microsoft.Build.Utilities;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public partial class CompileDatabaseSchemaTaskTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Named schemas: Should reproduce every type and the database hash")]
    public void Execute_MultipleSchemas_ShouldMatchRuntime()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string source = directory.File("Database.cs");
        string names = directory.File("Constants.cs");
        File.WriteAllText(names, """static class Names { public const string Owner = "Ad" + "min"; }""");
        File.WriteAllText(source, """
            using Assimalign.Cohesion.Database.Sql;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
            var engine = SqlDatabaseEngine.CreateBuilder("host");
            engine.AddDatabase(configure: (db) =>
            {
                SqlSchemaExtensions.AllowDestructiveChanges(builder: (db));
                ((db).Domain(name: ("price"))).DecimalType(scale: 2, precision: 10);
                SqlSchemaExtensions.Schema(declare: (s => (s).Table(configure: (table =>
                {
                    table.Column("cBoolean").BooleanType();
                    table.Column("cTinyint").TinyintType();
                    table.Column("cSmallint").SmallintType();
                    table.Column("cInt").IntType();
                    table.Column("cBigint").BigintType();
                    table.Column("cReal").RealType();
                    table.Column("cDouble").DoubleType();
                    table.Column("cDecimal").DecimalType();
                    table.Column("cChar").CharType(16);
                    table.Column("cVarchar").VarcharType(16);
                    table.Column("cText").TextType();
                    table.Column("cVarbinary").VarbinaryType(16);
                    table.Column("cBlob").BlobType();
                    table.Column("cDate").DateType();
                    table.Column("cTime").TimeType();
                    table.Column("cTimestamp").TimestampType();
                    table.Column("cTimestamptz").TimestamptzType();
                    table.Column("cInterval").IntervalType();
                    table.Column("cUuid").UuidType();
                    table.Column("cJson").JsonType();
                    table.Column("cJsonb").JsonbType();
                    table.Column("cAmount").DecimalType(scale: 2, precision: 12);
                    table.Column("cDomain").CustomType("price");
                    table.Column(name: "count").Default(value: (4)).IntType().NotNull();
                    table.Column("other").IntType().DefaultSql(sqlLiteral: "5");
                    table.Constraint("UQ").Unique(columns: ["count", "other"]);
                    table.Constraint("CK").Check(sql: "other > 0");
                    table.Index("IX").BTree("other", "count");
                }), name: "Users")), builder: db, name: (Names.Owner));
                db.Schema(s => s.Table("Users", t =>
                {
                    t.Column("a").IntType();
                    t.Column("b").IntType();
                    t.Constraint("FK").ForeignKey("a", "b")
                        .References(columns: new[] { "count", "other" }, table: "Users", schema: Names.Owner)
                        .OnUpdate(CompiledSchemaReferentialAction.Restrict)
                        .OnDelete(CompiledSchemaReferentialAction.SetNull);
                }));
            }, name: "app");
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, source, "Sql", engine);
        task.SourceFiles = [.. task.SourceFiles, new TaskItem(names)];
        var expected = SqlSchema.Compile("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Domain("price").DecimalType(10, 2);
            db.Schema("Admin", s => s.Table("Users", table =>
            {
                table.Column("cBoolean").BooleanType();
                table.Column("cTinyint").TinyintType();
                table.Column("cSmallint").SmallintType();
                table.Column("cInt").IntType();
                table.Column("cBigint").BigintType();
                table.Column("cReal").RealType();
                table.Column("cDouble").DoubleType();
                table.Column("cDecimal").DecimalType();
                table.Column("cChar").CharType(16);
                table.Column("cVarchar").VarcharType(16);
                table.Column("cText").TextType();
                table.Column("cVarbinary").VarbinaryType(16);
                table.Column("cBlob").BlobType();
                table.Column("cDate").DateType();
                table.Column("cTime").TimeType();
                table.Column("cTimestamp").TimestampType();
                table.Column("cTimestamptz").TimestamptzType();
                table.Column("cInterval").IntervalType();
                table.Column("cUuid").UuidType();
                table.Column("cJson").JsonType();
                table.Column("cJsonb").JsonbType();
                table.Column("cAmount").DecimalType(scale: 2, precision: 12);
                table.Column("cDomain").CustomType("price");
                table.Column("count").IntType().NotNull().Default(4);
                table.Column("other").IntType().DefaultSql("5");
                table.Constraint("UQ").Unique("count", "other");
                table.Constraint("CK").Check("other > 0");
                table.Index("IX").BTree("other", "count");
            }));
            db.Schema(s => s.Table("Users", t =>
            {
                t.Column("a").IntType();
                t.Column("b").IntType();
                t.Constraint("FK").ForeignKey("a", "b").References("Admin", "Users", ["count", "other"])
                    .OnUpdate(CompiledSchemaReferentialAction.Restrict).OnDelete(CompiledSchemaReferentialAction.SetNull);
            }));
        });

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeTrue(Errors(engine));
        File.ReadAllText(SchemaPath(task, "app")).ShouldBe(expected.CanonicalDocument);
        task.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(expected.Hash);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Builder use: Should refuse an unreadable declaration on its source line")]
    [InlineData("""foreach (var n in new[] { "A" }) t.Column(n).IntType();""")]
    [InlineData("""for (int i = 0; i < 1; i++) t.Column("A").IntType();""")]
    [InlineData("""while (false) t.Column("A").IntType();""")]
    [InlineData("""do { t.Column("A").IntType(); } while (false);""")]
    [InlineData("AddAuditColumns(t);")]
    [InlineData("""void Define() => t.Column("A").IntType(); Define();""")]
    [InlineData("""System.Action define = () => t.Column("A").IntType();""")]
    [InlineData("""var id = t.Column("A"); id.UuidType();""")]
    [InlineData("""var fk = t.Constraint("FK").ForeignKey("Id");""")]
    [InlineData("""var reference = t.Constraint("FK").ForeignKey("Id").References("T", "Id");""")]
    [InlineData("""var index = t.Index("IX");""")]
    [InlineData("""var constraint = t.Constraint("PK");""")]
    [InlineData("""Keep(t.Column("A").TextType());""")]
    [InlineData("var copy = t;")]
    public void Execute_UnsupportedBuilderUse_ShouldReportLine(string statement)
        => CheckLocation(statement, "COHDBSDK108");

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Declaration errors: Should identify the offending call")]
    [InlineData("""t.Column("Missing");""")]
    [InlineData("""t.Column("id").IntType();""", "COHDBSDK105")]
    [InlineData("""t.Constraint("U").Unique("unknown");""")]
    [InlineData("""t.Index("IX").BTree("unknown");""")]
    [InlineData("""t.Constraint("PK").PrimaryKey("unknown");""")]
    [InlineData("""t.Constraint("FK").ForeignKey("Id").References("T", "unknown");""")]
    [InlineData("""t.Constraint("FK").ForeignKey("Id").References("Other", "Id");""")]
    [InlineData("""t.Column("Wrong").Default("text").IntType();""")]
    [InlineData("""t.Constraint("CK").Check("Missing > 0");""")]
    [InlineData("""t.Column().IntType();""", "COHDBSDK102")]
    [InlineData("""t.Index().BTree("Id");""", "COHDBSDK102")]
    [InlineData("""t.Constraint().Check("Id > 0");""", "COHDBSDK102")]
    [InlineData("""t.Column("A").IntType().Default();""", "COHDBSDK109")]
    [InlineData("""t.Column("A").DefaultSql();""", "COHDBSDK104")]
    [InlineData("""t.Column("A").CustomType();""", "COHDBSDK102")]
    [InlineData("""t.Column("A").VarcharType();""", "COHDBSDK104")]
    [InlineData("""t.Column("A").VarcharType(99999999999);""", "COHDBSDK104")]
    [InlineData("""t.Column("A").VarcharType("x");""", "COHDBSDK104")]
    [InlineData("""t.Column("A").VarcharType("3");""", "COHDBSDK104")]
    [InlineData("""t.Column("A").CharType();""", "COHDBSDK104")]
    [InlineData("""t.Column("A").VarbinaryType();""", "COHDBSDK104")]
    [InlineData("""t.Column("A").DecimalType(scale: 1);""", "COHDBSDK104")]
    [InlineData("""t.Column("A").DecimalType(12, 1.5);""", "COHDBSDK104")]
    [InlineData("""t.Constraint("CK").Check();""", "COHDBSDK104")]
    [InlineData("""t.Constraint("PK").PrimaryKey();""", "COHDBSDK104")]
    [InlineData("""t.Constraint("U").Unique();""", "COHDBSDK104")]
    [InlineData("""t.Index("IX").BTree();""", "COHDBSDK104")]
    [InlineData("""t.Constraint("FK").ForeignKey().References("T", "Id");""", "COHDBSDK104")]
    [InlineData("""t.Constraint("FK").ForeignKey("Id").References();""", "COHDBSDK104")]
    [InlineData("""t.Constraint("FK").ForeignKey("Id").References("T");""", "COHDBSDK104")]
    [InlineData("""t.Constraint("FK").ForeignKey("Id").References("T", "Id").OnDelete();""", "COHDBSDK104")]
    [InlineData("""t.Constraint("FK").ForeignKey("Id").References("T", "Id").OnUpdate();""", "COHDBSDK104")]
    public void Execute_InvalidDeclaration_ShouldReportLine(string statement, string code = "COHDBSDK106")
        => CheckLocation(statement, code);

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Schema callbacks: Should report invalid uses at the enclosing declaration")]
    [InlineData("var other = db;", 3)]
    [InlineData("""var money = db.Domain("money"); money.DecimalType(8, 2);""", 3)]
    [InlineData("""db.Schema(s => { var other = s; });""", 3)]
    [InlineData("""db.Schema(s => { foreach (var name in new[] { "T" }) s.Table(name, t => t.Column("N").IntType()); });""", 3)]
    [InlineData("""db.Schema(s => { void Declare() => s.Table("T", t => t.Column("N").IntType()); Declare(); });""", 3)]
    [InlineData("var other = db;", 3, "COHDBSDK108", "Compile")]
    [InlineData("db.Domain().DecimalType(8, 2);", 3, "COHDBSDK102")]
    [InlineData("""db.Domain("price").DecimalType();""", 3, "COHDBSDK104")]
    [InlineData("""db.Domain("price").DecimalType(8);""", 3, "COHDBSDK104")]
    [InlineData("""db.Domain("price").DecimalType(8, "x");""", 3, "COHDBSDK104")]
    [InlineData("db.Schema();", 3, "COHDBSDK103")]
    [InlineData("db.Schema(s => s.Table(configure: t => { }));", 3, "COHDBSDK102")]
    [InlineData("""db.Schema(s => s.Table("T"));""", 3, "COHDBSDK103")]
    [InlineData("""db.Schema(s => s.Table("T", t => t.Column("A").IntType().Default()));""", 3, "COHDBSDK109")]
    [InlineData("""db.Schema(s => s.Table("T", t => t.Column("A").VarcharType(99999999999)));""", 3, "COHDBSDK104")]
    [InlineData("""db.Schema(s => s.Table("T", t => t.Column("A").VarcharType("x")));""", 3, "COHDBSDK104")]
    [InlineData("""db.Schema(s => s.Table("T", t => t.Column("A").DecimalType(precision: 5, scale: 99999999999)));""", 3, "COHDBSDK104")]
    [InlineData("""db.Schema(s => s.Table("T", t => t.Column("A").DecimalType(scale: 2)));""", 3, "COHDBSDK104")]
    [InlineData("""db.Schema(s => s.Table("T", t => t.Constraint("FK").ForeignKey("A").References("T", "A").OnUpdate("x")));""", 3, "COHDBSDK104")]
    public void Execute_OuterBuilder_ShouldReportEscape(string declaration, int line, string code = "COHDBSDK108", string factory = "Create")
    {
        using var directory = new TemporaryDirectory();
        string path = directory.File("Declaration.cs");
        File.WriteAllText(path, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            SqlSchema.{{factory}}("app", db => {
                {{declaration}}
            });
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, path, "Sql", engine);

        task.Execute().ShouldBeFalse();
        engine.Errors.ShouldContain(error => error.Code == code && error.File == path && error.LineNumber == line, Errors(engine));
        task.Schemas.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Fluent calls: Should identify the failing verb on a separate line")]
    [InlineData("""t.Constraint("FK").ForeignKey("Id")""", """.References("T", "missing");""", "COHDBSDK106")]
    [InlineData("""t.Column("Count").IntType()""", """.Default("text");""", "COHDBSDK106")]
    [InlineData("""t.Column("Count").IntType()""", ".TextType();", "COHDBSDK105")]
    [InlineData("""t.Index("IX")""", """.BTree("missing");""", "COHDBSDK106")]
    [InlineData("""t.Constraint("CK").Check("Id > 0");""", """t.Index("ck").BTree("Id");""", "COHDBSDK105")]
    [InlineData("""t.Column("Count").IntType()""", ".Default();", "COHDBSDK109")]
    [InlineData("""t.Column("Count")""", ".VarcharType(99999999999);", "COHDBSDK104")]
    [InlineData("""t.Constraint("CK")""", """.Check("BadColumn > 0");""", "COHDBSDK106")]
    public void Execute_Multiline_ShouldReportFailingCall(string first, string second, string code)
        => CheckLocation(first + "\n" + second, code, 6);

    private static void CheckLocation(string statement, string code, int line = 5)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string source = directory.File("Database.cs");
        File.WriteAllText(source, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            SqlSchema.Compile("app", db => db.Schema("Admin", s => s.Table("T", t =>
            {
                t.Column("Id").IntType();
                {{statement}}
            })));
            void AddAuditColumns(SqlTableBuilder t) => t.Column("Audit").IntType();
            void Keep(object builder) { }
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, source, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        engine.Errors.ShouldContain(error => error.Code == code && error.File == source && error.LineNumber == line, Errors(engine));
        task.Schemas.ShouldBeEmpty();
    }
}
