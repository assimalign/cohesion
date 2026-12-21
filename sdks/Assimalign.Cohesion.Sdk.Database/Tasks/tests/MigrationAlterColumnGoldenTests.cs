using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Sdk.Database.Tasks;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public sealed class MigrationAlterColumnGoldenTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Migration SQL: lowered statements and refusals match the golden corpus")]
    public void Generate_MigrationCorpus_ShouldMatchExpectedText()
    {
        // Arrange: framework ArgumentException suffixes must not depend on the runner's locale.
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

            // Act / Assert
            CompareCorpus();
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static void CompareCorpus()
    {
        // The corpus pins the forward and reverse SQL spellings independently of execution. Generate new shapes from a build without the
        // change under test, then run this test against that build and the changed build.
        var actual = new StringBuilder();
        var plans = MigrationAlterColumnCases.All().Select(item => (item.Name, Plan: MigrationAlterColumnCases.Plan(item.Previous, item.Desired)))
            .Concat(MigrationAlterColumnCases.RawPlans()).Concat(MigrationAlterColumnCases.DdlPlans())
            .Concat(MigrationAlterColumnCases.AssignmentRefusals().Select(item =>
                (item.Name, Plan: MigrationAlterColumnCases.Plan(item.Previous, item.Desired))));
        foreach (var item in plans)
        {
            actual.Append(item.Name).Append('\n');
            try
            {
                var steps = Render(item.Plan);
                foreach (var step in steps)
                {
                    actual.Append(step.StatementText).Append('\n').Append(step.RollbackStatementText ?? "<irreversible>").Append('\n');
                }
                actual.Append("Reversible: ").Append(steps.All(step => step.RollbackStatementText is not null)).Append('\n');
            }
            catch (DatabaseException refusal)
            {
                actual.Append("Refused: ").Append(refusal.Message).Append('\n');
            }
        }

        // Assert
        actual.ToString().ShouldBe(File.ReadAllText(GoldenPath()).Replace("\r\n", "\n"));
    }

    // The corpus includes incomplete operations which cannot be built as schema documents.
    private static List<(string StatementText, string? RollbackStatementText)> Render(SqlSchemaMigrationPlan plan)
    {
        var steps = new List<(string, string?)>();
        foreach (var operation in plan.Operations)
        {
            if (operation.Kind == Kind.AlterColumn)
            {
                SqlMigrationLowering.RenderAlterColumns(operation, (_, sql, undo) => Add(sql, undo),
                    SqlMigrationDefaultLiteral.CanonicalDefault);
                continue;
            }

            // Each identifier fixture uses a single column, index or check named after its table.
            try
            {
                string name = SqlMigrationLowering.Identifier(operation.ObjectName);
                string table = SqlMigrationLowering.QualifiedTable(operation.ParentName ?? operation.ObjectName);
                switch (operation.Kind)
                {
                    case Kind.AddTable:
                        Add($"CREATE TABLE IF NOT EXISTS {table} ({Column(operation.Table!.Columns[0])});", $"DROP TABLE IF EXISTS {table};");
                        break;
                    case Kind.AddColumn:
                        Add($"ALTER TABLE {table} ADD COLUMN {Column(operation.Column!)};", $"ALTER TABLE {table} DROP COLUMN {name};");
                        break;
                    case Kind.AddIndex:
                        Add($"CREATE INDEX IF NOT EXISTS {name} ON {table} ({name});", $"DROP INDEX IF EXISTS {name} ON {table};");
                        break;
                    case Kind.AddConstraint:
                        Add($"ALTER TABLE {table} ADD CONSTRAINT {name} CHECK ({operation.Constraint!.Expression!.CanonicalText});",
                            $"ALTER TABLE {table} DROP CONSTRAINT {name};");
                        break;
                    default:
                        throw new InvalidOperationException(operation.Kind.ToString());
                }
            }
            catch (Exception error) when (error is DatabaseException or ArgumentException or NotSupportedException)
            {
                string subject = operation.ParentName is null ? operation.ObjectName : $"{operation.ParentName}.{operation.ObjectName}";
                throw SqlMigrationLowering.InvalidDefinition("CS03105",
                    $"Cannot render SQL migration operation '{operation.Kind}' for '{subject}': {error.Message}", error);
            }
        }
        return steps;

        void Add(string sql, string? undo)
        {
            CreateDatabaseMigrationTask.ParseMigrationStatement(sql);
            if (undo is not null) { CreateDatabaseMigrationTask.ParseMigrationStatement(undo); }
            steps.Add((sql, undo));
        }

        static string Column(CompiledSchemaColumn column)
        {
            var builder = new StringBuilder();
            SqlMigrationLowering.AppendColumn(builder, column, SqlMigrationDefaultLiteral.CanonicalDefault);
            return builder.ToString();
        }
    }

    private static string GoldenPath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "MigrationAlterColumn.expected.txt");
}
