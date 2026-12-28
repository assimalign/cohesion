using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Sdk.Database.Tasks;
using Assimalign.Cohesion.Sdk.Database.Tasks.Internal;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public partial class CompileDatabaseSchemaTaskTests
{
    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Database builder: Should match the runtime document and hash for each registration")]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(true, """foreach (var login in logins) db.AddPrincipal(login, role, p => { });""")]
    [InlineData(true, """Action action = () => db.AddPrincipal(name, role, p => { }); action();""")]
    [InlineData(true, """void Configure() => db.Provisioning = SqlProvisioningMode.Apply; Configure();""")]
    [InlineData(true, """var copy = db; copy.AddPrincipal(name, role, p => { });""")]
    [InlineData(true, """AddLogins(db);""")]
    [InlineData(true, """db.AddPrincipal(name, role, p => { }).Schema("B", s => { });""", "B")]
    [InlineData(true, """db.Schema("B", s => { }).AddPrincipal(name, role, p => { }).Schema("C", s => { });""", "BC")]
    [InlineData(true, """db.AddPrincipal(name, role, p => { }).AddPrincipal("reader", role, p => { }).AllowDestructiveChanges().AddPrincipal("owner", role, p => { }).Domain("price").DecimalType(8, 2);""", "", true)]
    [InlineData(true, """var copy = db.Schema("B", s => { }).AddPrincipal(name, role, p => { });""", "B")]
    public void Execute_ExtensionRegistrations_ShouldWriteOneArtifactPerFactoryOrCallback(
        bool block, string setup, string extraSchemas = "", bool domain = false)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        string calls = block ? $$"""
            var role = DatabaseRole.Reader;
            var logins = new[] { name };
            void AddLogins(SqlDatabaseBuilder builder) => builder.AddPrincipal(name, role, p => { });
            sql.AddDatabase(sales, db =>
            {
                {{setup}}
                db.Schema(schema => schema.Table("orders", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_orders").PrimaryKey("Id");
                }));
            });
            sql.AddDatabase("ledger", db => db.Schema(ledger));
            sql.AddDatabase(SqlSchema.Create("reporting", db => db.Schema(schema => schema.Table("totals", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_totals").PrimaryKey("Id");
            }))));
            """ : """
            sql.AddDatabase(sales, db => SqlSchemaExtensions.Schema(declare: schema => schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            }), builder: db));
            sql.AddDatabase("ledger", db => SqlSchemaExtensions.Schema(db, ledger));
            SqlSchemaExtensions.AddDatabase(sql, SqlSchema.Create("reporting", db => db.Schema(schema => schema.Table("totals", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_totals").PrimaryKey("Id");
            }))));
            """;
        var task = ExtensionTask(directory, engine, $$"""
            const string sales = "sal" + "es";
            var ledger = SqlSchema.Create("ledger", db => db.Schema(schema => schema.Table("entries", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_entries").PrimaryKey("Id");
            })));
            {{calls}}
            """, block);

        // Act
        task.Execute().ShouldBeTrue(Errors(engine));

        // Assert
        task.Schemas.Select(item => item.ItemSpec).ShouldBe(["ledger", "reporting", "sales"]);
        foreach (var (database, tableName) in new[] { ("sales", "orders"), ("ledger", "entries"), ("reporting", "totals") })
        {
            var expected = SqlSchema.Compile(database, db =>
            {
                if (database == "sales")
                {
                    foreach (char name in extraSchemas) { db.Schema(name.ToString(), _ => { }); }
                    if (domain)
                    {
                        db.AllowDestructiveChanges();
                        db.Domain("price").DecimalType(8, 2);
                    }
                }
                db.Schema(schema => schema.Table(tableName, table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint($"PK_{tableName}").PrimaryKey("Id");
                }));
            });
            File.ReadAllText(SchemaPath(task, database)).ShouldBe(expected.CanonicalDocument);
            File.ReadAllText(HashPath(task, database)).ShouldBe(expected.Hash + "\n");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Database builder: Should report each unreadable registration once on its line")]
    [InlineData("""sql.AddDatabase(name, db => db.Schema(schema => { }));""", true)]
    [InlineData("""sql.AddDatabase("db", db => other.Schema(schema => { }));""", true)]
    [InlineData("""sql.AddDatabase(name, db => SqlSchemaExtensions.Schema(db, schema => { }));""", false)]
    [InlineData("""sql.AddDatabase("db", db => SqlSchemaExtensions.Schema(other, schema => { }));""", false)]
    [InlineData("sql.AddDatabase(\"db\", db => { var copy = db;\ncopy.Schema(s => { }); });", true)]
    [InlineData("sql.AddDatabase(\"db\", db => AddLogins(db));\nvoid AddLogins(SqlDatabaseBuilder db) => db.Schema(s => { });", true)]
    [InlineData("""sql.AddDatabase("db", db => { while (false) db.Schema(s => { }); });""", true, "used inside a loop")]
    [InlineData("""sql.AddDatabase("db", db => { Action declare = () => db.Schema(s => { }); });""", true, "captured in another function")]
    [InlineData("""sql.AddDatabase("db", db => { void Declare() => db.Schema(s => { }); });""", true, "captured in another function")]
    [InlineData("""sql.AddDatabase("db", db => { foreach (var n in new[] { name }) db.AddPrincipal(n, DatabaseRole.Reader, p => { }).Schema(s => { }); });""", true, "used inside a loop")]
    [InlineData("""sql.AddDatabase("db", db => { Console.WriteLine(db); db.Schema(s => { }); });""", true, "passed to other code")]
    [InlineData("""sql.AddDatabase("db", db => { Console.WriteLine(db.Schema(s => { })); });""", true, "passed to other code")]
    [InlineData("""sql.AddDatabase("db", db => { var domain = db.Domain("price"); db.Schema(s => { }); });""", true, "stored or used outside a direct call")]
    public void Execute_InvalidExtensionAnchor_ShouldRejectDatabaseName(string statement, bool block, string? reason = null)
    {
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        var task = ExtensionTask(directory, engine, statement, block);

        task.Execute().ShouldBeFalse();

        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(reason is null ? "COHDBSDK102" : "COHDBSDK108");
        if (reason is not null) { error.Message.ShouldNotBeNull().ShouldContain(reason, Case.Sensitive); }
        error.File.ShouldBe(directory.File("Program.cs"));
        error.LineNumber.ShouldBe(Array.FindIndex(File.ReadAllLines(error.File), line => line.Contains(".Schema(", StringComparison.Ordinal)) + 1);
        task.Schemas.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Runtime scripts: Should report only the script refusal across a registration chain")]
    [InlineData("""db.Script("001", "CREATE TABLE t (id INT)")""")]
    [InlineData("""db.Scripts((session, receipts, token) => new([]))""")]
    [InlineData("""db.Script("001", "SELECT 1").Schema("B", s => { })""")]
    [InlineData("""db.Schema("B", s => { }).Scripts((session, receipts, token) => new([])).Schema("C", s => { })""")]
    public void Execute_ExtensionWithScript_ShouldRefuseIncompleteArtifact(string script)
    {
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        var task = ExtensionTask(directory, engine, $$"""
            sql.AddDatabase("sales", db =>
            {
                SqlSchemaExtensions.Schema(db, schema => schema.Table("orders", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_orders").PrimaryKey("Id");
                }));
                {{script}};
            });
            """, block: null);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("COHDBSDK110");
        task.Schemas.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Unrelated Schema methods and extension blocks are ignored")]
    public void Execute_UnrelatedSchemaMethods_ShouldIgnoreBoth()
    {
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        var task = ExtensionTask(directory, engine, """
            sql.AddDatabase("ignored", db => db.Schema(unrelated: schema => { }));
            new Unrelated().Schema(schema => { });
            SqlSchema.Create("sales", db => db.Schema(schema => schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            })));
            """, block: false, otherTypes: """
            public sealed class Unrelated
            {
                public void Schema(Action<SqlSchemaBuilder> declare) { }
            }
            public static class UnrelatedExtensions
            {
                extension(SqlDatabaseBuilder builder)
                {
                    public void Schema(Action<SqlSchemaBuilder> unrelated) { }
                }
            }
            """);

        task.Execute().ShouldBeTrue(Errors(engine));

        task.Schemas.ShouldHaveSingleItem().ItemSpec.ShouldBe("sales");
    }

    private static CompileDatabaseSchemaTask ExtensionTask(TemporaryDirectory directory, RecordingBuildEngine engine,
        string statements, bool? block, string otherTypes = "")
    {
        string path = directory.File("Program.cs");
        string source = $$"""
            using System;
            using Assimalign.Cohesion.Database.Security;
            using Assimalign.Cohesion.Database.Sql;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

            namespace Assimalign.Cohesion.Sdk.Database.Tests;
            {{otherTypes}}
            public static class Consumer
            {
                public static void Configure(SqlDatabaseEngineBuilder sql, SqlDatabaseBuilder other, string name)
                {
                    {{statements}}
                }
            }
            """;
        File.WriteAllText(path, source);
        string[] framework = [.. GetFrameworkReferenceAssemblyPaths(),
            Path.Combine(AppContext.BaseDirectory, "Assimalign.Cohesion.Database.Security.dll"),
            Path.Combine(AppContext.BaseDirectory, "Assimalign.Cohesion.Database.Types.dll")];
        var task = CreateTask(directory, path, "Sql", engine, framework);
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var consumer = CSharpCompilation.Create("Consumer", [tree],
            task.ReferencePaths.Select(item => MetadataReference.CreateFromFile(item.ItemSpec)), options);
        consumer.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        // A factory still produces an artifact if the extractor overlooks its consumer.
        // Check the actual bound overloads as well as the resulting artifact count.
        var model = consumer.GetSemanticModel(tree);
        var registrations = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => model.GetSymbolInfo(call).Symbol).OfType<IMethodSymbol>()
            .Where(method => method.Name == "Schema" && method.ContainingType.Name != nameof(SqlDatabaseSchemaBuilder) || method.Name == "AddDatabase" &&
                method.Parameters[^1].Type.Name == nameof(SqlSchema)).ToArray();
        registrations.ShouldNotBeEmpty();
        foreach (var method in registrations)
        {
            bool expected = otherTypes.Length == 0;
            if (expected && block.HasValue) { method.ContainingType.IsExtension.ShouldBe(block.Value); }
            CSharpSchemaExtractor.IsSchemaRegistration(method).ShouldBe(expected);
        }
        return task;
    }
}
