using System;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    internal SqlBoundExpression PlanMigrationConversion(SqlCatalogTable previous, SqlCatalogColumn column)
    {
        var target = column.DomainName is { } name && _functions.Types.TryGetDomain(name, out var domain)
            ? domain : SqlType.ForStorage(column.Type);
        return PlanColumnRewrite(previous, column, target, null,
            null, recastDefault: false).Conversion
            ?? new SqlBoundColumn(FindColumnOrdinal(previous, column.Name));
    }

    private SqlAlterColumnPlan PlanAlterColumnType(SqlTableReference reference, SqlAlterColumnTypeAction change)
    {
        var table = ResolveTable(reference);
        var previous = table.Columns[FindColumnOrdinal(table, change.Column.ColumnName)];
        if (previous.Generation is not null) { throw GeneratedAlter(previous.Name); }
        var type = ResolveColumnType(change.Column);
        // TYPE must recast the old default. Report its repair before attempting
        // to resolve volatility or evaluate an unavailable call.
        if (previous.DefaultLiteral is not null)
        {
            var bound = SqlPlanExecutor.BindStoredDefault(table, previous, _functions, _catalog.DefaultCollation, _cancellationToken);
            if (bound is SqlBoundDefault value) { bound = value.Value; }
            if (bound is SqlBoundFailure failure) { failure.Raise(); }
        }
        // PostgreSQL tablecmds.c:15263: the target declaration selects its collation.
        var column = new SqlCatalogColumn(previous.Name, type.Storage, previous.IsNullable,
            previous.DefaultLiteral ?? type.DefaultLiteral, ResolveColumnCollation(change.Column, type.Storage), type.IsDomain ? type.Name : null,
            previous.DefaultLiteral is null ? DefaultCalls(type.DefaultLiteral) : previous.DefaultFunctionCalls,
            previous.Identity, previous.MissingValueLiteral) { Spatial = type.Spatial };
        return PlanColumnRewrite(table, column, type, change.UsingExpression, reference);
    }

    private bool RequiresColumnRewrite(SqlCatalogColumn previous, SqlCatalogColumn column)
        => previous.Spatial?.Kind != column.Spatial?.Kind || previous.Spatial?.Srid != column.Spatial?.Srid ||
            previous.Type.Type != column.Type.Type || previous.Type.Scale != column.Type.Scale ||
            previous.Type.ElementType is not null && !SqlExpressionEvaluator.SameOutputTypeInfo(previous.Type, column.Type) ||
            !string.Equals(previous.DomainName, column.DomainName, StringComparison.OrdinalIgnoreCase) ||
            (previous.Collation ?? _catalog.DefaultCollation).Id != (column.Collation ?? _catalog.DefaultCollation).Id;

    private SqlAlterColumnPlan PlanColumnRewrite(SqlCatalogTable table, SqlCatalogColumn column, SqlType target,
        SqlExpression? expression, SqlTableReference? reference, bool recastDefault = true)
    {
        int ordinal = FindColumnOrdinal(table, column.Name);
        var previous = table.Columns[ordinal];
        if (previous.Enum is not null || target.Enum is not null)
        {
            throw new SqlPlanningException("CK00001", ErrorMessages.EnumAlterUnsupported);
        }
        var scope = new SqlExpressionEvaluator(table.Columns, _parameters, defaultCollation: _catalog.DefaultCollation,
            functions: _functions, cancellationToken: _cancellationToken,
            relation: reference);
        DatabaseType source = previous.Type.Type;
        SqlBoundExpression operand = new SqlBoundColumn(ordinal);
        SqlType? previousDomain = previous.DomainName is { } name && _functions.Types.TryGetDomain(name, out var registeredDomain)
            ? registeredDomain : null;
        SqlType? domain = previousDomain;
        if (expression is not null)
        {
            ValidateAlterUsing(expression);
            ValidateFunctionCalls(expression);
            ValidateExpression(expression, scope);
            source = scope.StaticTypeOf(expression);
            operand = scope.Bind(expression);
            domain = scope.SourceDomain(expression);
        }
        // PostgreSQL tablecmds.c:14949-14998 binds the original row, then requires
        // COERCION_ASSIGNMENT for both an implicit column value and a USING result.
        var conversion = BindAlterAssignment(operand, source, domain, target, column.Name,
            expression is SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null },
            source != DatabaseType.Array ? null : expression is null ? previous.Type.ElementType : scope.ElementOf(expression));

        string? text = recastDefault && previous.DefaultLiteral is not null
            ? RecastColumnDefault(previous, target, previousDomain) : column.DefaultLiteral;
        bool literalDefault = text is not null &&
            SqlPersistedExpression.IsDefaultLiteral(SqlPersistedExpression.Load(text, "ALTER COLUMN DEFAULT"));
        var replacement = new SqlCatalogColumn(column.Name, column.Type, column.IsNullable, text, column.Collation,
            column.DomainName, literalDefault ? [] : column.DefaultFunctionCalls, column.Identity, column.MissingValueLiteral)
            { Spatial = column.Spatial, RecastDefault = text is not null && !literalDefault && (recastDefault && previous.DefaultLiteral is not null || column.RecastDefault) };
        // Only widening facets preserve physical values. Narrowing VARCHAR may
        // trim trailing spaces; CHAR width changes may repad (tablecmds.c:15142-15199).
        bool compatible = expression is null && !RequiresColumnRewrite(previous, replacement) &&
            (column.Type.MaxLength is null || previous.Type.MaxLength is { } length && column.Type.MaxLength >= length) &&
            (column.Type.Precision is null || previous.Type.Precision is { } precision && column.Type.Precision >= precision) &&
            !(column.Type.Type == DatabaseType.Character && column.Type.MaxLength != previous.Type.MaxLength);
        return new SqlAlterColumnPlan(table, replacement, AllowDefaultChange: true,
            compatible ? null : conversion, TypeChange: true);
    }

    private string RecastColumnDefault(SqlCatalogColumn previous, SqlType target, SqlType? previousDomain)
    {
        // Strip the column's implicit coercion by binding its original expression.
        // Only unknown strings acquired the old column identity; numeric/Boolean
        // literals already have their own identity (tablecmds.c:15269-15304).
        var expression = SqlPersistedExpression.Load(previous.DefaultLiteral!, "ALTER COLUMN DEFAULT");
        if (SqlSequenceDefault.IsCandidate(expression))
        {
            if (!CanAssignInsertType(DatabaseType.Int64, target.Storage.Type))
            { throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DefaultTypeIncompatible, previous.Name, DatabaseType.Int64, target.Storage.Type)); }
            return previous.DefaultLiteral!;
        }
        var scope = new SqlExpressionEvaluator([], null, defaultCollation: _catalog.DefaultCollation,
            functions: _functions, cancellationToken: _cancellationToken, foldConstants: false);
        SqlDefinitionBinder.PinCalls(expression, scope, previous.DefaultFunctionCalls);
        ValidateExpression(expression, scope);
        bool resolvedString = expression is SqlLiteralExpression { LiteralType: SqlLiteralType.String };
        var source = resolvedString ? previous.Type.Type : scope.StaticTypeOf(expression);
        var domain = resolvedString ? previousDomain : scope.SourceDomain(expression);
        var operand = resolvedString
            ? SqlPlanExecutor.BindDefaultExpression(previous, "ALTER COLUMN DEFAULT", _functions,
                _catalog.DefaultCollation, _cancellationToken, declaring: true)
            : scope.Bind(expression);
        var conversion = BindAlterAssignment(operand, source, domain, target, previous.Name,
            expression is SqlLiteralExpression { LiteralType: SqlLiteralType.Null },
            source != DatabaseType.Array ? null : resolvedString ? previous.Type.ElementType : scope.ElementOf(expression));
        if (SqlPlanExecutor.DefaultVolatility(expression, scope) != SqlFunctionVolatility.Immutable)
        {
            // The DEFAULT binder supplies assignment coercion on every evaluation.
            // Persisting the original tree avoids CAST growth and explicit truncation.
            return previous.DefaultLiteral!;
        }
        var evaluator = SqlExpressionEvaluator.ForExecution(null, _cancellationToken);
        var value = evaluator.Evaluate(conversion, []);
        SqlPlanExecutor.EnsureFiniteDefault(value);
        return SqlPlanExecutor.FrozenDefaultLiteral(value, target.Storage.Type);
    }

    private void ValidateAlterUsing(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlFunctionCallExpression call && _functions.Catalog.IsAggregate(call.FunctionName))
        {
            throw new SqlPlanningException("CK00001", ErrorMessages.AlterTypeUsingScalarOnly, expression.Location);
        }
        foreach (var child in Children(expression)) { ValidateAlterUsing(child); }
    }

    // ATPrepAlterColumnType checks assignment coercion before examining any rows.
    // For two arrays, apply the scalar rule to the element types, even for empty arrays.
    internal static bool CanAssign(DatabaseType source, DatabaseType? element, DatabaseTypeInfo target, SqlCast?[] casts)
    {
        if (source == DatabaseType.Array && target.Type is DatabaseType.String or DatabaseType.Character) { return true; }
        if (target.ElementType is { } destination)
        {
            if (source != DatabaseType.Array || element is null) { return false; }
            source = element.Value;
            target = destination;
        }
        if (source == DatabaseType.Array) { return false; }
        var cast = casts[(int)source];
        return cast is null ? source == target.Type : cast.Context != SqlCastContext.Explicit;
    }

    private SqlBoundCast BindAlterAssignment(SqlBoundExpression operand, DatabaseType source, SqlType? domain,
        SqlType target, string column, bool unknownLiteral, DatabaseTypeInfo? element)
    {
        return BindAssignment(operand, source, domain, target, column, unknownLiteral, _functions, _catalog.DefaultCollation, element);
    }

    internal static SqlBoundCast BindAssignment(SqlBoundExpression operand, DatabaseType source, SqlType? domain,
        SqlType target, string column, bool unknownLiteral, SqlFunctionEnvironment functions, Collation collation,
        DatabaseTypeInfo? element, bool generated = false)
    {
        var casts = functions.Types.ResolveCasts(domain, target);
        if (source != DatabaseType.Null && !unknownLiteral &&
            !CanAssign(source, element?.Type, target.Storage, casts))
        {
            throw new SqlPlanningException("CS02064", string.Format(CultureInfo.CurrentCulture,
                generated ? ErrorMessages.GenerationAssignment : ErrorMessages.AlterTypeAssignmentRequired, column, SqlType.NameOf(source), target.Name));
        }
        // Domain validation runs with all converted columns through the shared write
        // checker, rather than invoking the target domain twice for each row.
        return new SqlBoundCast(operand, target.Name, SqlType.ForStorage(target.Storage), casts,
            functions.Database, collation, sourceType: source, assignment: true);
    }
}
