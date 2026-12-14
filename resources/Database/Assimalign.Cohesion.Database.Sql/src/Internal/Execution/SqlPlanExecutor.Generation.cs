using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Declaration sees the entire row, including later declarations. Rebinding always
    // pins calls before resolving types, including during function replacement.
    internal static SqlBoundGeneration BindGeneration(SqlCatalogTable table, int ordinal, Collation collation,
        SqlFunctionEnvironment functions, CancellationToken cancellationToken, out SqlStoredGeneration generation,
        SqlExpression? declaration = null, IReadOnlyList<SqlColumnDefinition>? declarations = null)
    {
        var column = table.Columns[ordinal];
        var expression = declaration ?? SqlPersistedExpression.Load(column.Generation!.Text, column.Name);
        var scope = new SqlExpressionEvaluator(table.Columns, null, defaultCollation: collation, functions: functions,
            cancellationToken: cancellationToken, foldConstants: false);
        if (declaration is null) { SqlDefinitionBinder.PinCalls(expression, scope, column.Generation!.Calls); }
        else { SqlPlanner.ValidateDeclaredCalls(expression, functions.Catalog); }

        Validate(expression);
        SqlPersistedExpression.Bind(expression, scope, declaring: declaration is not null);
        SqlPlanner.ValidateExpression(expression, scope);
        var target = (column.DomainName is { } name ? functions.Types.Find(name) : null) ?? SqlType.ForStorage(column.Type);
        var value = SqlPlanner.BindAssignment(scope.Bind(expression), scope.StaticTypeOf(expression), scope.SourceDomain(expression),
            target, column.Name, expression is SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null },
            functions, collation, generated: true);
        generation = declaration is null ? column.Generation! : new SqlStoredGeneration(
            SqlPersistedExpression.Canonicalize(expression, column.Name), SqlDefinitionBinder.FunctionCalls(expression, scope));
        return new SqlBoundGeneration(ordinal, value, SqlBoundTableCache.ColumnOrdinals(table, expression));

        void Validate(SqlExpression node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node is SqlColumnReferenceExpression reference)
            {
                int input = FindColumnOrdinal(table, reference.ColumnName);
                if (input == ordinal || table.Columns[input].Generation is not null ||
                    declarations?[input].GenerationExpression is not null ||
                    reference.TableAlias is not null && !reference.TableAlias.Equals(table.Name, StringComparison.OrdinalIgnoreCase) ||
                    reference.SchemaName is not null && !reference.SchemaName.Equals(table.Schema, StringComparison.OrdinalIgnoreCase))
                {
                    throw InvalidGeneration(column.Name);
                }
            }
            if (node is SqlParameterExpression or SqlStarExpression or SqlQualifiedStarExpression or SqlSubqueryExpression
                or SqlExistsExpression or SqlQuantifiedComparisonExpression or SqlInExpression { Subquery: not null })
            {
                throw InvalidGeneration(column.Name);
            }
            if (node is SqlFunctionCallExpression call) { SqlCheckSyntax.CheckFunction(scope, call, column.Name); }
            foreach (var child in SqlPlanner.Children(node)) { Validate(child); }
        }
    }

    private static SqlPlanningException InvalidGeneration(string column)
        => new("CS03087", string.Format(CultureInfo.CurrentCulture, ErrorMessages.GeneratedExpressionInvalid, column));

    // A NULL input still participates in generation. On a generated table only,
    // defer the NOT NULL check until the complete row is available.
    private static object? CoerceInput(object? value, SqlCatalogTable table, int ordinal)
        => value is null && table.HasGeneratedColumns ? null : CoerceForColumn(value, table.Columns[ordinal]);

    // All scalar inputs are final. No generated assignment can read another, so
    // no dependency sort or copy of the proposed row is necessary.
    private static void ComputeGenerated(SqlBoundTable bound, object?[] values, SqlExpressionEvaluator evaluator, int addedOrdinal = -1)
    {
        foreach (var item in bound.Generated!)
        {
            if (addedOrdinal >= 0 && item.Ordinal != addedOrdinal) { continue; }
            object? value = evaluator.Evaluate(item.Value, values, copySharedBinary: true);
            values[item.Ordinal] = value is null ? null : CoerceForColumn(value, bound.Table.Columns[item.Ordinal]);
        }
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is null && !bound.Table.Columns[i].IsNullable)
            {
                throw SqlEvaluationException.NotNullViolation(bound.Table.Columns[i].Name);
            }
        }
    }

    private void EnsureGenerationIndependent(SqlCatalogTable table, string name, CancellationToken cancellationToken)
    {
        if (!table.HasGeneratedColumns) { return; }
        int ordinal = FindColumnOrdinal(table, name);
        foreach (var generated in _definitions.Get(table, cancellationToken).Generated!)
        {
            if (Array.IndexOf(generated.Inputs, ordinal) >= 0)
            {
                throw new SqlPlanningException(SqlExecutionException.DependentObjectsCode,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.GeneratedDependency, name, table.Columns[generated.Ordinal].Name));
            }
        }
    }
}
