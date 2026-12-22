using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Shouldly;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tasks;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

internal static class MigrationSql
{
    internal static List<string> Render(SqlCompiledSchema? current, SqlCompiledSchema desired)
    {
        var statements = new List<string>();
        SqlSchemaMigrationPlanner.PlanForScript(current, desired, (_, text) => statements.Add(text));
        return statements;
    }

    internal static string[] Statements(CreateDatabaseMigrationTask task)
    {
        // Only the four header lines belong to the SDK. An extra comment is a difference.
        string[] statements = File.ReadAllLines(task.MigrationPath).Skip(4).ToArray();
        var parser = new SqlQueryParser(new SqlQueryParserOptions
        {
            ExpressionNestingLimit = SqlQueryParserOptions.MaximumExpressionNestingLimit,
        });
        foreach (string statement in statements)
        {
            parser.Parse(statement).Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error, statement);
        }
        return statements;
    }

    internal static string[] VerifyFile(string name, SqlCompiledSchema? current, SqlCompiledSchema desired,
        string? expectedRefusal = null)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, engine, current, desired);
        var expected = new List<string>();
        SqlSchemaMigrationPlan plan;
        try
        {
            plan = SqlSchemaMigrationPlanner.PlanForScript(current, desired, (_, sql) => expected.Add(sql));
        }
        catch (SqlSchemaMigrationException refusal)
        {
            if (expectedRefusal is not null) { refusal.Diagnostics[0].Code.ShouldBe(expectedRefusal, name); }
            task.Execute().ShouldBeFalse(name);
            var error = engine.Errors.ShouldHaveSingleItem();
            error.Code.ShouldBe(refusal.Diagnostics[0].Code, name);
            error.Message.ShouldBe(refusal.Message, name);
            Directory.GetFiles(directory.Path, "*.sql", SearchOption.AllDirectories).ShouldBeEmpty(name);
            Directory.GetFiles(directory.Path, "*.schema.json", SearchOption.AllDirectories).Length.ShouldBe(current is null ? 1 : 2, name);
            return [];
        }

        expectedRefusal.ShouldBeNull(name);

        // Act
        bool created = task.Execute();

        // Assert
        if (plan.IsEmpty)
        {
            created.ShouldBeFalse(name);
            engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("COHDBSDK204", name);
            Directory.GetFiles(directory.File("migrations/orders")).Select(Path.GetFileName).ShouldBe(["0001_initial.schema.json"], name);
            return [];
        }
        created.ShouldBeTrue(name + ": " + string.Join("; ", engine.Errors.Select(error => error.Message)));
        string[] statements = Statements(task);
        statements.ShouldBe(expected.ToArray(), name);
        string prefix = current is null ? "0001" : "0002";
        string file = $"-- Cohesion database migration {prefix}_{task.MigrationName}\n" +
            $"-- Source schema: {plan.SourceHash ?? "<empty>"}\n-- Target schema: {plan.TargetHash}\n" +
            "-- Each migration statement commits independently.\n" + string.Join('\n', expected) + "\n";
        File.ReadAllBytes(task.MigrationPath).ShouldBe(Encoding.UTF8.GetBytes(file), name);
        SqlCompiledSchemaSerializer.Read(task.BaselinePath).Hash.ShouldBe(desired.Hash, name);
        return statements;
    }

    internal static CreateDatabaseMigrationTask CreateTask(TemporaryDirectory directory, RecordingBuildEngine engine,
        SqlCompiledSchema? current, SqlCompiledSchema desired)
    {
        Directory.CreateDirectory(directory.File("schemas"));
        SqlCompiledSchemaSerializer.Write(directory.File("schemas/orders.schema.json"), desired);
        File.WriteAllText(directory.File("schemas/schemas.manifest"), "orders\n");
        if (current is not null)
        {
            Directory.CreateDirectory(directory.File("migrations/orders"));
            SqlCompiledSchemaSerializer.Write(directory.File("migrations/orders/0001_initial.schema.json"), current);
        }
        return new CreateDatabaseMigrationTask
        {
            BuildEngine = engine, SchemaDirectory = directory.File("schemas"), DatabaseName = "orders",
            MigrationsRoot = directory.File("migrations"), MigrationName = "alter-column", Model = "Sql", ProjectDirectory = directory.Path,
        };
    }
}
