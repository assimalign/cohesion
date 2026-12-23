using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private async Task<DatabaseResult> ExecuteRenameAsync(SqlRenamePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (plan.ColumnName is null && SqlSystemViews.Relations.Any(view =>
            string.Equals(view.Schema, plan.Table.Schema, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(view.Name, plan.NewName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new SqlPlanningException("CS04021", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutorExecuteRenameAsyncSqlPlanning, plan.Table.Schema, plan.NewName));
        }
        await AcquireObjectLockAsync(statement, plan.Table.Schema, plan.Table.Name, "ALTER TABLE RENAME", cancellationToken).ConfigureAwait(false);
        EnsureCurrentDefinition(plan.Table);
        if (!plan.Table.HasVirtualColumns) { EnsureNoViewReads(plan.Table, plan.ColumnName, rename: true); }
        if (plan.ColumnName is not null)
        {
            FindColumnOrdinal(plan.Table, plan.ColumnName);
            if (plan.Table.FindColumn(plan.NewName) is not null)
            {
                throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.RenameColumnCollision, plan.NewName, plan.Table.Name));
            }
        }
        else if (_catalog.TryGetTable(plan.Table.Schema, plan.NewName, out _) || _catalog.TryGetView(plan.Table.Schema, plan.NewName, out _))
        {
            throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.RenameTableCollision, plan.Table.Schema, plan.NewName));
        }
        if (plan.ColumnName is null)
        {
            // Forward-only script receipts retain authored targets; changing those historical
            // claims would invalidate checksum/target verification on a later Build.
            var claims = _catalog.GetIndexes(plan.Table.ObjectId).Select(index => SqlObjectIdentity.Index(plan.Table.Schema, plan.Table.Name, index.Name))
                .Append(SqlObjectIdentity.Table(plan.Table.Schema, plan.Table.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var dependent = _catalog.Scripts.FirstOrDefault(script => script.Objects.Any(claims.Contains));
            if (dependent is not null)
            {
                throw new SqlPlanningException("CS03302", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutorExecuteRenameAsyncSqlPlanning2, plan.Table.Name, dependent.Name));
            }
        }

        // A new incoming FK must acquire this parent's exclusive lock before publication, so
        // the set is stable now. Lock children by identity, including ownership and stale-definition checks.
        var children = IncomingReferences(plan.Table).Select(reference => reference.Child)
            .Where(child => child.ObjectId != plan.Table.ObjectId).DistinctBy(child => child.ObjectId)
            .OrderBy(child => child.ObjectId).ToArray();
        foreach (var child in children)
        {
            // Only FK names change on this child; sequence ownership/options do not.
            // Its table X serializes the metadata, and taking a child sequence lock here
            // would reverse the established sequence-before-target-table order.
            await statement.Coordinator.LockManager.AcquireAsync(statement.DdlLockOwner,
                LockResource.Object(child.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
            SqlSequenceExecution.CheckGrant(statement, statement.DdlLockOwner);
            EnsureCanChange(child.Owner, child.Name, child.OwningSchema, "ALTER TABLE RENAME dependency", statement);
            EnsureCurrentDefinition(child);
        }
        EnsureCurrentDefinition(plan.Table);
        _definitions.Get(plan.Table, cancellationToken).RequireBoundChecks();
        var checks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var constraint in plan.Table.Constraints.Where(constraint => constraint.Kind == SqlCatalogConstraintKind.Check))
        {
            checks.Add(constraint.Name, RewriteRenameExpression(plan, constraint.CheckExpression!, constraint.Name));
        }
        foreach (var index in _catalog.GetIndexes(plan.Table.ObjectId).Where(index => index.Predicate is not null))
        { checks.Add(index.Name, RewriteRenameExpression(plan, index.Predicate!, index.Name)); }
        string RenameColumn(string name) => plan.ColumnName is not null && string.Equals(name, plan.ColumnName, StringComparison.OrdinalIgnoreCase) ? plan.NewName : name;
        var columns = plan.Table.Columns.Select(column => new SqlCatalogColumn(RenameColumn(column.Name), column.Type,
            column.IsNullable, column.DefaultLiteral, column.Collation, column.DomainName, column.DefaultFunctionCalls, column.Identity, column.MissingValueLiteral)
        {
            RecastDefault = column.RecastDefault,
            Spatial = column.Spatial,
            Generation = column.Generation is { } generated
                ? generated with { Text = RewriteRenameExpression(plan, generated.Text, column.Name) } : null,
        }).ToArray();
        // Bind rewritten definitions before any mutation. Renaming never re-resolves a recorded call.
        var provisional = new SqlCatalogTable(plan.Table.ObjectId, plan.Table.Schema,
            plan.ColumnName is null ? plan.NewName : plan.Table.Name, columns,
            plan.Table.PrimaryKeyColumns.Select(RenameColumn).ToArray(), plan.Table.Owner, plan.Table.OwningSchema,
            droppedColumnOrdinals: plan.Table.DroppedColumnOrdinals);
        for (int i = 0; i < columns.Length; i++)
        {
            if (columns[i].Generation is not null)
            {
                BindGeneration(provisional, i, _catalog.DefaultCollation, _definitions.Functions, cancellationToken, out _);
            }
        }
        foreach (var constraint in plan.Table.Constraints.Where(constraint => constraint.Kind == SqlCatalogConstraintKind.Check))
        {
            var predicate = SqlPersistedExpression.Load(checks[constraint.Name], $"CHECK '{constraint.Name}'");
            BindPersistedCheck(predicate, provisional, _catalog.DefaultCollation, _definitions.Functions, constraint.CheckFunctionCalls, cancellationToken);
        }
        var (updated, refresh) = await SelfCommitAsync(statement, PublishAsync(cancellationToken)).ConfigureAwait(false);
        if (refresh) { _definitions.RefreshDefinitions(CancellationToken.None); }
        List<Exception>? failures = null;
        foreach (var table in children.Prepend(updated))
        {
            try
            {
                // The catalog republishes each incoming FK owner in the same commit.
                _catalog.TryGetTable(table.Schema, table.Name, out var published);
                _definitions.Get(published, CancellationToken.None);
            }
            catch (Exception failure)
            {
                // Every published version needs binding even if an earlier one failed.
                (failures ??= []).Add(failure);
            }
        }
        if (failures is not null) { throw new AggregateException(failures); }
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);

        async ValueTask<(SqlCatalogTable Table, bool Refresh)> PublishAsync(CancellationToken token)
        {
            // Rebinding can run application code. Prepare outside both catalog monitors.
            // Another rename publishes its functions before refreshing the shared cache,
            // so on retry read the generation first and refresh against at least that image.
            bool retry = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                ulong? generation = plan.Table.HasVirtualColumns ? _catalog.DdlGeneration : null;
                if (retry) { _definitions.RefreshDefinitions(token); }
                var dependents = generation.HasValue ? RenameDependents(plan, provisional, statement, token) : default;
                var renamed = await _catalog.TryRenameAsync(plan.Table, plan.ColumnName, plan.NewName,
                    checks, statement.ScriptReceipt, token, columns, generation, dependents.Views, dependents.Functions).ConfigureAwait(false);
                if (renamed is not null) { return (renamed, dependents.Functions is { Length: > 0 }); }
                retry = true;
            }
        }
    }

    private (SqlCatalogView[] Views, SqlCatalogFunction[] Functions) RenameDependents(
        SqlRenamePlan plan, SqlCatalogTable provisional, SqlStatementContext statement, CancellationToken token)
    {
        var table = plan.Table;
        string schema = table.Schema;
        string name = plan.ColumnName is null ? plan.NewName : table.Name;
        string? column = plan.ColumnName;
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (column is null) { keys.Add(SqlObjectIdentity.Table(schema, table.Name), SqlObjectIdentity.Table(schema, name)); }
        else { keys.Add(SqlObjectIdentity.Column(table.ObjectId, column), SqlObjectIdentity.Column(table.ObjectId, plan.NewName)); }
        foreach (var item in table.Columns)
        {
            if (column is null || column.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
            {
                keys.Add(SqlObjectIdentity.FunctionColumn(schema, table.Name, item.Name),
                    SqlObjectIdentity.FunctionColumn(schema, name, column is null ? item.Name : plan.NewName));
            }
        }
        string Replace(string key) => keys.GetValueOrDefault(key, key);
        var views = _catalog.Views.Where(view => column is null ? view.TableDependencies.Contains(table.ObjectId)
            : view.Dependencies.Any(keys.ContainsKey)).Select(view =>
        {
            EnsureCanChange(view.Owner, view.Name, view.OwningSchema, "ALTER TABLE RENAME dependency", statement);
            string text = SqlPlanner.RenameQuery(_catalog, _definitions.Functions, plan, view.Definition, view.FunctionCalls, null, token);
            return new SqlCatalogView(view.Schema, view.Name, text, view.Columns, view.TableDependencies,
                view.Dependencies.Select(Replace).ToArray(), view.FunctionCalls, view.Owner, view.OwningSchema);
        }).ToArray();
        var functions = _catalog.Functions.Where(function => function.Dependencies.Any(keys.ContainsKey)).Select(function =>
        {
            EnsureCanChange(function.Owner, function.Name, function.OwningSchema, "ALTER TABLE RENAME dependency", statement);
            string text = SqlPlanner.RenameQuery(_catalog, _definitions.Functions, plan, function.Body[1..^1],
                function.BodyFunctionCalls, function, token);
            return new SqlCatalogFunction(function.Name, function.Signature, function.ParameterNames, function.ParameterTypes,
                function.ReturnType, function.Volatility, function.IsStrict, "(" + text + ")", function.Dependencies.Select(Replace).ToArray(),
                function.Owner, function.OwningSchema, function.BodyFunctionCalls);
        }).ToArray();
        SqlPlanner.ValidateRenamedQueries(_catalog, _definitions.Functions, provisional, views, functions, token);
        return (views, functions);
    }

    private static string RewriteRenameExpression(SqlRenamePlan plan, string text, string name)
    {
        // Re-lex only column-reference nodes in the predicate's single-table scope. Names used as
        // functions, types, collations or literal contents are never candidates for replacement.
        const string prefix = "SELECT * FROM __cohesion_expression WHERE ";
        string source = prefix + text;
        var select = (SqlSelectExpression)SqlQueryRequest.FromSql(source, null, SqlQueryRequest.CeilingParserOptions).Statement.SqlExpression;
        var replacements = new SortedDictionary<int, (int Length, string Text)>();
        Visit(select.Where!);
        var result = new StringBuilder(source);
        foreach (var (start, replacement) in replacements.Reverse())
        {
            result.Remove(start, replacement.Length).Insert(start, replacement.Text);
        }
        return SqlPersistedExpression.Canonicalize(SqlPersistedExpression.Load(result.ToString(prefix.Length, result.Length - prefix.Length),
            $"predicate '{name}'"), $"predicate '{name}'");

        void Visit(SqlExpression expression)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlColumnReferenceExpression column)
            {
                int start = column.Location!.Start;
                var lexer = new TokenLexer(source.AsSpan(start), SqlLanguageProfile.Instance.ToLexerOptions());
                int components = column.SchemaName is not null ? 3 : column.TableAlias is not null ? 2 : 1;
                for (int component = 0; component < components; component++)
                {
                    lexer.MoveNext();
                    var token = lexer.Current;
                    bool rename = plan.ColumnName is null
                        ? component == components - 2 && string.Equals(column.TableAlias, plan.Table.Name, StringComparison.OrdinalIgnoreCase)
                        : component == components - 1 && string.Equals(column.ColumnName, plan.ColumnName, StringComparison.OrdinalIgnoreCase);
                    if (rename)
                    {
                        replacements[start + token.Position] = (token.Value.Length, "\"" + plan.NewName.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"");
                    }
                    if (component + 1 < components) { lexer.MoveNext(); } // dot
                }
            }
            foreach (var child in SqlPlanner.Children(expression)) { Visit(child); }
        }
    }
}
