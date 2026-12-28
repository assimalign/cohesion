using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private static void ValidateInference(SqlExpression expression, SqlExpressionEvaluator scope)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlSubqueryExpression or SqlExistsExpression or SqlQuantifiedComparisonExpression or
            SqlWindowExpression or SqlNextValueExpression or SqlStarExpression or SqlInExpression { Values: null } ||
            expression is SqlFunctionCallExpression call && !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName) &&
            (SqlSequenceExecution.IsFunction(call.FunctionName) || scope.Functions.Catalog.IsAggregate(call.FunctionName)))
        { throw new SqlPlanningException("CS05092", ErrorMessages.UpsertPredicateInvalid, expression.Location); }
        foreach (var child in Children(expression)) { ValidateInference(child, scope); }
    }

    // An update that moves a unique key decides which later proposals conflict, and may take a key
    // that another update of the statement gives up. A foreign key refers to such a key as well.
    private static bool MovesUniqueKey(SqlCatalogTable table, SqlOnConflictPlan plan)
    {
        foreach (var index in plan.UniqueIndexes)
        {
            // A predicate may depend on any column.
            if (index.Predicate is not null) { return true; }
            foreach (string name in index.ColumnNames)
            {
                int ordinal = FindColumnOrdinal(table, name);
                if (table.Columns[ordinal].Generation is not null) { return true; }
                for (int i = 0; i < plan.Assignments.Count; i++) { if (plan.Assignments[i].Ordinal == ordinal) { return true; } }
            }
        }
        return false;
    }

    private SqlOnConflictPlan? BindOnConflict(SqlInsertExpression insert, SqlCatalogTable table)
    {
        if (insert.OnConflict is not { } clause) { return null; }
        if (clause.Action == SqlOnConflictAction.DoUpdate) { RecordReferentialSequenceUsage(table, deleting: false); }
        SqlBoundExpression? inference = null;
        List<(SqlCatalogIndex Index, string Proof)>? proofs = null;
        if (clause.TargetWhere is { } targetWhere)
        {
            var scope = new SqlExpressionEvaluator(table.Columns, _parameters,
                [new(new SqlRelationSource(table), insert.Table, 0)], defaultCollation: _catalog.DefaultCollation,
                functions: _functions, cancellationToken: _cancellationToken, foldConstants: false);
            ValidateInference(targetWhere, scope);
            ValidateFunctionCalls(targetWhere, allowNextValue: false);
            ValidatePredicate(targetWhere, scope, "ON CONFLICT target WHERE");
            inference = scope.BindPredicate(targetWhere);
        }
        var indexes = ReadIndexes(table.ObjectId);
        var arbiters = new List<SqlCatalogIndex>();
        if (clause.TargetKind == SqlOnConflictTargetKind.None)
        {
            if (clause.Action == SqlOnConflictAction.DoUpdate) { throw Invalid(ErrorMessages.UpsertTargetRequired); }
            arbiters.AddRange(indexes.FindAll(index => index.IsUnique));
        }
        else if (clause.TargetKind == SqlOnConflictTargetKind.Constraint)
        {
            if (!TryReadIndex(table.ObjectId, clause.ConstraintName!, out var index) || !index.IsUnique || index.Predicate is not null)
            {
                string reason = table.Constraints.Exists(constraint => string.Equals(constraint.Name, clause.ConstraintName, StringComparison.OrdinalIgnoreCase))
                    ? ErrorMessages.UpsertConstraintNotUnique : ErrorMessages.UpsertConstraintMissing;
                throw Invalid(reason);
            }
            arbiters.Add(index);
        }
        else
        {
            var columns = new HashSet<string>(clause.Columns, StringComparer.OrdinalIgnoreCase);
            foreach (string column in columns)
            {
                if (table.FindColumn(column) is null) { throw Invalid(ErrorMessages.UpsertIndexMissing); }
            }
            if (inference is null)
            {
                arbiters.AddRange(indexes.FindAll(index => index.IsUnique && index.Predicate is null && columns.SetEquals(index.ColumnNames)));
            }
            else
            {
                foreach (var index in indexes)
                {
                    if (!index.IsUnique || !columns.SetEquals(index.ColumnNames)) { continue; }
                    if (index.Predicate is null) { arbiters.Add(index); }
                    else if (ProvePartialIndex(table, index, [inference], out _, arbiter: true) is { } proof)
                    {
                        arbiters.Add(index);
                        (proofs ??= []).Add((index, proof));
                    }
                }
            }
            if (arbiters.Count == 0) { throw Invalid(ErrorMessages.UpsertIndexMissing); }
        }

        var source = new SqlRelationSource(table);
        // The target and EXCLUDED expose the same columns in adjacent slots.
        int width = table.Columns.Count;
        var scopeColumns = new SqlCatalogColumn[2 * width];
        for (int i = 0; i < width; i++)
        {
            scopeColumns[i] = scopeColumns[i + width] = table.Columns[i];
        }
        var evaluator = new SqlExpressionEvaluator(scopeColumns, _parameters,
            [new(source, insert.Table, 0), new(source, clause.Excluded, width)],
            defaultCollation: _catalog.DefaultCollation, functions: _functions, cancellationToken: _cancellationToken,
            foldConstants: false);
        var assignments = new List<(int Ordinal, SqlBoundExpression Value)>();
        var assigned = new HashSet<int>();
        foreach (var assignment in clause.Assignments)
        {
            int ordinal = FindColumnOrdinal(table, assignment.ColumnName);
            // PostgreSQL src/backend/rewrite/rewriteHandler.c:1168 rejects repeated whole-column assignments.
            if (!assigned.Add(ordinal))
            { throw new SqlPlanningException("CS01019", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.DuplicateAssignment, assignment.ColumnName), assignment.Value.Location); }
            ValidateGeneratedWrite(table.Columns[ordinal], assignment.Value);
            if (table.Columns[ordinal].Identity is { IsAlways: true } && assignment.Value is not SqlDefaultExpression)
            { throw SqlPlanningException.IdentityViolation(assignment.ColumnName, ErrorMessages.IdentityUpdateForbidden); }
            if (assignment.Value is SqlDefaultExpression) { assignments.Add((ordinal, SqlBoundDefaultItem.Instance)); continue; }
            Validate(assignment.Value);
            assignments.Add((ordinal, evaluator.Bind(assignment.Value)));
            IncludeAssignment(table.Columns[ordinal], assignment.Value, evaluator);
        }
        if (clause.Where is not null) { Validate(clause.Where, "ON CONFLICT DO UPDATE WHERE"); }
        if (proofs is not null)
        {
            return new SqlPartialOnConflictPlan(arbiters, indexes.FindAll(index => index.IsUnique), clause.Action == SqlOnConflictAction.DoUpdate,
                assignments, clause.Where is null ? null : evaluator.BindPredicate(clause.Where), proofs);
        }
        return new(arbiters, indexes.FindAll(index => index.IsUnique), clause.Action == SqlOnConflictAction.DoUpdate, assignments,
            clause.Where is null ? null : evaluator.BindPredicate(clause.Where));

        SqlPlanningException Invalid(string reason)
        {
            string target = clause.TargetKind == SqlOnConflictTargetKind.Constraint
                ? clause.ConstraintName! : "(" + string.Join(", ", clause.Columns) + ")";
            return new("CS03035", string.Format(CultureInfo.CurrentCulture, ErrorMessages.UpsertArbiterInvalid,
                target, table.Schema, table.Name, reason), insert.Location);
        }

        void Validate(SqlExpression expression, string? predicateClause = null)
        {
            if (ContainsAggregate(expression))
            { throw new SqlPlanningException("CS05017", ErrorMessages.UpsertAggregate, expression.Location); }
            if (ContainsStar(expression))
            { throw new SqlPlanningException("CS05013", ErrorMessages.UpsertStar, expression.Location); }
            if (predicateClause is null) { ValidateExpression(expression, evaluator); }
            else { ValidatePredicate(expression, evaluator, predicateClause); }
        }
    }
}
