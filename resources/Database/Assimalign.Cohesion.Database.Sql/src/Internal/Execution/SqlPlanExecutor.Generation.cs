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
        SqlExpression? declaration = null, IReadOnlyList<SqlColumnDefinition>? declarations = null,
        bool isVirtual = false, int offset = 0, bool deferBindingFailure = false)
    {
        using var window = new SqlWindowBinding(functions);
        var column = table.Columns[ordinal];
        isVirtual |= column.IsVirtual;
        var expression = declaration ?? SqlPersistedExpression.Load(column.Generation!.Text, column.Name);
        var scope = new SqlExpressionEvaluator(table.Columns, null, defaultCollation: collation, functions: functions,
            cancellationToken: cancellationToken, foldConstants: false)
        { GenerationOffset = offset, IsVirtualGeneration = isVirtual };
        try
        {
            if (isVirtual)
            {
                if (column.Type.Type == DatabaseType.Array) { throw new SqlPlanningException("CK00001", ErrorMessages.ArrayUnsupported); }
                if (declaration is not null) { SqlPlanner.RefuseStoredArray(declaration, table.Columns); }
            }
            if (isVirtual && column.DomainName is not null) { throw VirtualExpression(); }
            if (declaration is null) { SqlDefinitionBinder.PinCalls(expression, scope, column.Generation!.Calls); }
            else { SqlPlanner.ValidateDeclaredCalls(expression, functions.Catalog); }

            Validate(expression);
            SqlPersistedExpression.Bind(expression, scope, declaring: declaration is not null);
            SqlPlanner.ValidateExpression(expression, scope);
            var target = (column.DomainName is { } name ? functions.Types.Find(name) : null) ?? SqlType.ForStorage(column.Type);
            var operand = scope.Bind(expression);
            if (target.Enum is { } type) { operand = scope.BindEnum(expression, operand, type); }
            var value = SqlPlanner.BindAssignment(operand, scope.StaticTypeOf(expression), scope.SourceDomain(expression),
                target, column.Name, expression is SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null },
                functions, collation, target.Storage.ElementType is null ? null : scope.ElementOf(expression), generated: true);
            if (isVirtual && functions.Types.HasApplicationCasts)
            {
                SqlPartialIndexPredicate.ValidateConversions(value.Casts, target, expression, scope, expression.Location);
            }
            generation = declaration is null ? column.Generation! : new SqlStoredGeneration(
                SqlPersistedExpression.Canonicalize(expression, column.Name), SqlDefinitionBinder.FunctionCalls(expression, scope), isVirtual);
            return new SqlBoundGeneration(ordinal, value, SqlBoundTableCache.ColumnOrdinals(table, expression), window.Usage);
        }
        catch (DatabaseException failure) when (deferBindingFailure && !SqlPlanningException.IsCollationMismatch(failure))
        {
            generation = column.Generation!;
            string subject = string.Format(CultureInfo.CurrentCulture, ErrorMessages.GeneratedColumnSubject,
                column.Name, table.Schema, table.Name);
            var bound = SqlStoredDefinitionFailure.Create(expression, scope, failure, subject, ErrorMessages.GenerationResultContext,
                generation.Text, isVirtual ? ErrorMessages.VirtualGenerationRepairRequired : ErrorMessages.StoredGenerationRepairRequired,
                (column.Type.ElementType ?? column.Type).Type, table, column.Name, SqlFunctionVolatility.Immutable);
            return new SqlBoundGeneration(ordinal, bound, SqlBoundTableCache.ColumnOrdinals(table, expression), SqlWindowUsage.KeepBase);
        }

        void Validate(SqlExpression node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node is SqlColumnReferenceExpression reference)
            {
                int input = FindColumnOrdinal(table, reference.ColumnName);
                if (isVirtual && table.Columns[input].DomainName is not null) { throw VirtualExpression(); }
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
            if (node is SqlFunctionCallExpression call)
            {
                var function = SqlCheckSyntax.CheckFunction(scope, call, column.Name);
                if (isVirtual && function is not null && !SqlStandardLibrary.Contains(function))
                { throw VirtualExpression(); }
            }
            if (isVirtual && (node is SqlCastExpression cast && SqlPlanner.ResolveCastTarget(cast, functions.Types).IsDomain ||
                node is SqlJsonFunctionExpression json && scope.JsonReturning(json).IsDomain))
            { throw VirtualExpression(); }
            foreach (var child in SqlPlanner.Children(node)) { Validate(child); }
        }
    }

    internal static SqlPlanningException VirtualExpression()
        => new("CS03090", ErrorMessages.VirtualExpression);

    private static SqlPlanningException InvalidGeneration(string column)
        => new("CS03087", string.Format(CultureInfo.CurrentCulture, ErrorMessages.GeneratedExpressionInvalid, column));

    // A NULL input still participates in generation. On a generated table only,
    // defer the NOT NULL check until the complete row is available.
    private static object? CoerceInput(object? value, SqlCatalogTable table, int ordinal)
        => value is null && table.HasGeneratedColumns ? null : CoerceForColumn(value, table.Columns[ordinal]);

    // This marker lives only in execution frames. Temporary row codecs already
    // round-trip Boolean values. Outer joins supply null for an absent row.
    private static readonly object _virtualRowPresent = true;

    private static void ValidateVirtualNotNull(SqlCatalogColumn column, SqlBoundGeneration item,
        object?[] values, SqlExpressionEvaluator evaluator)
    {
        object? value = evaluator.Evaluate(item.Value, values);
        if (value is null) { throw SqlEvaluationException.NotNullViolation(column.Name); }
        CoerceForColumn(value, column);
    }

    // All scalar inputs are final. No generated assignment can read another, so
    // no dependency sort or copy of the proposed row is necessary.
    private static void ComputeGenerated(SqlBoundTable bound, object?[] values, SqlExpressionEvaluator evaluator, int addedOrdinal = -1)
    {
        foreach (var item in bound.Generated!)
        {
            if (addedOrdinal >= 0 && item.Ordinal != addedOrdinal) { continue; }
            var column = bound.Table.Columns[item.Ordinal];
            if (column.IsVirtual)
            {
                values[item.Ordinal] = _virtualRowPresent;
                if (!column.IsNullable) { ValidateVirtualNotNull(column, item, values, evaluator); }
                continue;
            }
            object? value = evaluator.Evaluate(item.Value, values, copySharedBinary: true);
            values[item.Ordinal] = value is null ? null : CoerceForColumn(value, column);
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
