using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tests;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class MigrationAlterColumnGoldenTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Migration SQL: lowered statements and refusals match the golden corpus")]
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

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Malformed operations retain the script renderer's diagnostics")]
    public void Render_InvalidOperation_ShouldReportSharedCode()
    {
        // These payloads can only be supplied directly, never by a diff of validated documents.
        CompiledSchemaColumn value = new("Value", DatabaseType.Int32, true);
        var cases = new (SqlSchemaMigrationOperation Operation, string Code)[]
        {
            (new((Kind)byte.MaxValue, SqlSchemaMigrationSafety.Safe, "Unknown"), "CS03106"),
            (new(Kind.AlterColumn, SqlSchemaMigrationSafety.Safe, "Value", column: value, previousColumn: value), "CS03106"),
            (new(Kind.AlterColumn, SqlSchemaMigrationSafety.Safe, "Value", "Orders", column: value), "CS03106"),
            (new(Kind.AlterColumn, SqlSchemaMigrationSafety.Safe, "Other", "Orders", column: value, previousColumn: value), "CS03106"),
            (new(Kind.AddColumn, SqlSchemaMigrationSafety.Safe, "Value", "Orders",
                column: new("Value", DatabaseType.Decimal, true, Scale: 2)), "CS03105"),
            (new(Kind.AddColumn, SqlSchemaMigrationSafety.Safe, "Value", "Orders",
                column: new("Value", DatabaseType.Array, true)), "CS05057"),
        };

        foreach (var (operation, code) in cases)
        {
            // Act / Assert
            var plan = new SqlSchemaMigrationPlan(null, "target", [operation]);
            var failure = Should.Throw<SqlSchemaMigrationException>(() => SqlSchemaScriptRenderer.Render(null, plan, null));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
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
        actual.ToString().ShouldBe(File.ReadAllText(MigrationAlterColumnCases.GoldenPath).Replace("\r\n", "\n"));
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

            // The DDL fixtures each add one object. Exercise the real renderer in both
            // directions, including for payloads rejected by compiled document validation.
            var drop = operation.Kind switch
            {
                Kind.AddTable => Kind.DropTable,
                Kind.AddColumn => Kind.DropColumn,
                Kind.AddIndex => Kind.DropIndex,
                Kind.AddConstraint => Kind.DropConstraint,
                _ => throw new InvalidOperationException(operation.Kind.ToString()),
            };
            var reverse = new SqlSchemaMigrationOperation(drop, SqlSchemaMigrationSafety.Destructive,
                operation.ObjectName, operation.ParentName);
            Add(Statement(operation), Statement(reverse));
        }
        return steps;

        static string Statement(SqlSchemaMigrationOperation operation)
        {
            var statements = new List<string>();
            SqlSchemaScriptRenderer.Render(null, new(null, "target", [operation]), (_, text) => statements.Add(text));
            return statements.ShouldHaveSingleItem();
        }

        void Add(string sql, string? undo)
        {
            CheckSyntax(sql);
            if (undo is not null) { CheckSyntax(undo); }
            steps.Add((sql, undo));
        }

        static void CheckSyntax(string text)
        {
            var parser = new SqlQueryParser(new SqlQueryParserOptions
            {
                ExpressionNestingLimit = SqlQueryParserOptions.MaximumExpressionNestingLimit,
            });
            parser.Parse(text).Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error, text);
        }
    }
}
