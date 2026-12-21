using System;
using System.IO;
using System.Linq;

using Microsoft.Build.Utilities;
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
    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Schema extensions extract callbacks once and reuse factory declarations")]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_ExtensionRegistrations_ShouldWriteOneArtifactPerFactoryOrCallback(bool block)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        string calls = block ? """
            sql.AddDatabase(sales, db => db.Schema(schema => schema.Table<SalesOrder>("orders", table => table.Key(row => row.Id))));
            sql.AddDatabase("ledger", db => db.Schema(ledger));
            sql.AddDatabase(SqlSchema.Create("reporting", schema => schema.Table<SalesOrder>("totals", table => table.Key(row => row.Id))));
            """ : """
            sql.AddDatabase(sales, db => SqlSchemaExtensions.Schema(declare: schema => schema.Table<SalesOrder>("orders", table => table.Key(row => row.Id)), builder: db));
            sql.AddDatabase("ledger", db => SqlSchemaExtensions.Schema(db, ledger));
            SqlSchemaExtensions.AddDatabase(sql, SqlSchema.Create("reporting", schema => schema.Table<SalesOrder>("totals", table => table.Key(row => row.Id))));
            """;
        var task = ExtensionTask(directory, engine, $$"""
            const string sales = "sal" + "es";
            var ledger = SqlSchema.Create("ledger", schema => schema.Table<SalesOrder>("entries", table => table.Key(row => row.Id)));
            {{calls}}
            """, block);

        // Act
        task.Execute().ShouldBeTrue(Errors(engine));

        // Assert
        task.Schemas.Select(item => item.ItemSpec).ShouldBe(["ledger", "reporting", "sales"]);
        foreach (var (database, tableName) in new[] { ("sales", "orders"), ("ledger", "entries"), ("reporting", "totals") })
        {
            var expected = SqlSchema.Compile(database, schema => schema.Table<SalesOrder>(tableName, table => table.Key(row => row.Id)));
            File.ReadAllText(SchemaPath(task, database)).ShouldBe(expected.CanonicalDocument);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Extension callbacks require a constant name and the enclosing database receiver")]
    [InlineData("""sql.AddDatabase(name, db => db.Schema(schema => { }));""", true)]
    [InlineData("""sql.AddDatabase("db", db => other.Schema(schema => { }));""", true)]
    [InlineData("""sql.AddDatabase(name, db => SqlSchemaExtensions.Schema(db, schema => { }));""", false)]
    [InlineData("""sql.AddDatabase("db", db => SqlSchemaExtensions.Schema(other, schema => { }));""", false)]
    public void Execute_InvalidExtensionAnchor_ShouldRejectDatabaseName(string statement, bool block)
    {
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        var task = ExtensionTask(directory, engine, statement, block);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("COHDBSDK102");
        task.Schemas.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Runtime scripts beside a schema extension are refused")]
    [InlineData("""db.Script("001", "CREATE TABLE t (id INT)")""")]
    [InlineData("""db.Scripts((session, receipts, token) => new([]))""")]
    public void Execute_ExtensionWithScript_ShouldRefuseIncompleteArtifact(string script)
    {
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        var task = ExtensionTask(directory, engine, $$"""
            sql.AddDatabase("sales", db =>
            {
                SqlSchemaExtensions.Schema(db, schema => schema.Table<SalesOrder>("orders", table => table.Key(row => row.Id)));
                {{script}};
            });
            """, block: false);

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
            SqlSchema.Create("sales", schema => schema.Table<SalesOrder>("orders", table => table.Key(row => row.Id)));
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
        string statements, bool block, string otherTypes = "")
    {
        string path = directory.File("Program.cs");
        string source = $$"""
            using System;
            using Assimalign.Cohesion.Database.Sql;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

            namespace Assimalign.Cohesion.Sdk.Database.Tests;
            public sealed record SalesOrder(long Id, string Item);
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
        var framework = GetFrameworkReferenceAssemblyPaths();
        var task = CreateTask(directory, path, "Sql", engine, framework);
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        if (block)
        {
            // Instance members win overload resolution today. Bind the real add-on metadata
            // against just the surviving builder signatures to exercise extension syntax.
            var identity = typeof(SqlDatabaseBuilder).Assembly.GetName();
            string reference = directory.File(identity.Name + ".dll");
            var builders = CSharpSyntaxTree.ParseText($$"""
                [assembly: System.Reflection.AssemblyVersion("{{identity.Version}}")]
                namespace Assimalign.Cohesion.Database.Sql;
                public sealed class SqlDatabaseBuilder { }
                public sealed class SqlDatabaseEngineBuilder
                {
                    public SqlDatabaseEngineBuilder AddDatabase(string name, System.Action<SqlDatabaseBuilder> configure) => this;
                }
                """, parseOptions);
            var emit = CSharpCompilation.Create(identity.Name, [builders],
                framework.Select(file => MetadataReference.CreateFromFile(file)), options).Emit(reference);
            emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
            task.ReferencePaths = task.ReferencePaths.Select(item =>
                Path.GetFileName(item.ItemSpec) == Path.GetFileName(reference) ? new TaskItem(reference) : item).ToArray();
        }
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var consumer = CSharpCompilation.Create("Consumer", [tree],
            task.ReferencePaths.Select(item => MetadataReference.CreateFromFile(item.ItemSpec)), options);
        consumer.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        // A factory still produces an artifact if the extractor overlooks its consumer.
        // Check the actual bound overloads as well as the resulting artifact count.
        var model = consumer.GetSemanticModel(tree);
        var registrations = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => model.GetSymbolInfo(call).Symbol).OfType<IMethodSymbol>()
            .Where(method => method.Name == "Schema" || method.Name == "AddDatabase" &&
                method.Parameters[^1].Type.Name == nameof(SqlSchema)).ToArray();
        registrations.ShouldNotBeEmpty();
        foreach (var method in registrations)
        {
            bool expected = otherTypes.Length == 0;
            if (expected) { method.ContainingType.IsExtension.ShouldBe(block); }
            CSharpSchemaExtractor.IsSchemaRegistration(method).ShouldBe(expected);
        }
        return task;
    }
}
