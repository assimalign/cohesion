using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private async Task<DatabaseResult> ExecuteDefinitionAsync(SqlDefinitionPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var environment = _definitions.Functions;
        switch (plan.Expression)
        {
            case SqlCreateFunctionExpression create:
            {
                if (create.OrReplace && PreviousFunction(create) is { } previous)
                {
                    var prepared = PrepareReplacement(create, statement, cancellationToken, previous);
                    await SelfCommitAsync(statement, _catalog.ReplaceFunctionAsync(previous, prepared.Replacement, statement.ScriptReceipt,
                        () => _definitions.Publish(prepared.Candidate), cancellationToken)).ConfigureAwait(false);
                    return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
                }
                var definition = SqlDefinitionBinder.Declare(create, environment, _catalog.DefaultCollation, statement.ProvisioningSchema,
                    _catalog, cancellationToken: cancellationToken);
                EnsureAcyclic("F:" + definition.Signature, definition.Dependencies);
                var nesting = SqlFunctionNesting.Measure(create.Body, definition.BodyFunctionCalls, environment.Catalog);
                if (create.Body is SqlSubqueryExpression)
                {
                    var bound = SqlDefinitionBinder.Bind(definition, environment, _catalog.DefaultCollation,
                        cancellationToken, catalog: _catalog, revalidate: true);
                    nesting = bound.Nesting;
                }
                nesting.Validate(_definitions.ExpressionNestingLimit, create.Body.Location);
                await SelfCommitAsync(statement, (statement.ScriptReceipt is null ? _catalog.CreateFunctionAsync(definition, cancellationToken) : _catalog.CreateFunctionAsync(definition, statement.ScriptReceipt, cancellationToken))).ConfigureAwait(false);
                break;
            }
            case SqlCreateEnumExpression create:
            {
                var definition = SqlDefinitionBinder.Declare(create, environment, statement.ProvisioningSchema);
                await SelfCommitAsync(statement, statement.ScriptReceipt is null
                    ? _catalog.CreateDomainAsync(definition, cancellationToken)
                    : _catalog.CreateDomainAsync(definition, statement.ScriptReceipt, cancellationToken)).ConfigureAwait(false);
                break;
            }
            case SqlAlterEnumExpression alter:
            {
                ulong generation = _catalog.DdlGeneration;
                var type = _catalog.Domains.FirstOrDefault(item => item.Name.Equals(alter.Name, StringComparison.OrdinalIgnoreCase));
                if (type?.Enum is not { } current)
                {
                    bool missing = environment.Types.Find(alter.Name) is null;
                    throw new SqlPlanningException(missing ? "CS01052" : "CS01110", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        missing ? ErrorMessages.EnumTypeMissing : ErrorMessages.EnumTypeRequired, alter.Name), alter.Location);
                }
                CheckDefinitionOwner(type.Name, type.Owner, type.OwningSchema, statement, "ALTER");
                var updated = alter.OldLabel is { } old ? current.Rename(old, alter.NewLabel)
                    : current.Add(alter.NewLabel, alter.IfNotExists, alter.Neighbor, alter.IsAfter);
                if (alter.OldLabel is not null) { CheckEnumRename(current, alter.OldLabel, cancellationToken); }

                // A skipped script statement still needs its durable receipt.
                if (updated != current || statement.ScriptReceipt is not null)
                {
                    var replacement = updated == current ? type : new SqlCatalogDomain(type.Name, "ENUM", null, false, null, null,
                        [], type.Owner, type.OwningSchema) { Enum = updated };
                    var candidate = _definitions.PrepareEnum(type, replacement, cancellationToken);
                    await SelfCommitAsync(statement, _catalog.AlterEnumAsync(type, replacement, environment.Types.EnumBinding!, generation, statement.ScriptReceipt,
                        () => _definitions.Publish(candidate), cancellationToken)).ConfigureAwait(false);
                }
                return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
            }
            case SqlDropTypeExpression drop:
            {
                var names = new List<string>();
                foreach (string name in drop.Names.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var type = _catalog.Domains.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (type?.Enum is null)
                    {
                        if (drop.IfExists && environment.Types.Find(name) is null) { continue; }
                        throw new SqlPlanningException("CS01052", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                            ErrorMessages.EnumTypeMissing, name), drop.Location);
                    }
                    CheckDefinitionOwner(type.Name, type.Owner, type.OwningSchema, statement);
                    EnsureNoDependents(SqlDefinitionBinder.DomainKey(name));
                    names.Add(type.Name);
                }
                await SelfCommitAsync(statement, _catalog.DropEnumsAsync(names, SqlDefinitionBinder.DropTypeKey(drop.Names),
                    statement.ScriptReceipt, cancellationToken)).ConfigureAwait(false);
                break;
            }
            case SqlCreateDomainExpression create:
            {
                var definition = SqlDefinitionBinder.Declare(create, environment, _catalog.DefaultCollation, statement.ProvisioningSchema);
                EnsureAcyclic(SqlDefinitionBinder.DomainKey(definition.Name), definition.Dependencies);
                await SelfCommitAsync(statement, (statement.ScriptReceipt is null ? _catalog.CreateDomainAsync(definition, cancellationToken) : _catalog.CreateDomainAsync(definition, statement.ScriptReceipt, cancellationToken))).ConfigureAwait(false);
                break;
            }
            case SqlDropFunctionExpression drop:
            {
                var parameterTypes = drop.ParameterTypes.Select(type => SqlDefinitionBinder.ResolveType(type, environment)).ToArray();
                string signature = SqlDefinitionBinder.Signature(drop.Name, parameterTypes);
                var definition = _catalog.Functions.FirstOrDefault(function => function.Signature.Equals(signature, StringComparison.OrdinalIgnoreCase));
                if (definition is null)
                {
                    if (environment.Catalog.GetOverloads(drop.Name).Any(function => function is not SqlExpressionFunction &&
                        SqlDefinitionBinder.Key(function).Equals("F:" + signature, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new SqlExecutionException(SqlDefinitionBinder.NativeCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.NativeFunctionDrop, signature));
                    }
                    throw new SqlExecutionException(SqlEvaluationException.UnregisteredFunctionCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlFunctionMissing, signature), location: drop.Location);
                }
                CheckDefinitionOwner(definition.Name, definition.Owner, definition.OwningSchema, statement);
                EnsureNoDependents("F:" + signature);
                await SelfCommitAsync(statement, (statement.ScriptReceipt is null ? _catalog.DropFunctionAsync(signature, cancellationToken) : _catalog.DropFunctionAsync(signature, parameterTypes.Select(SqlDefinitionBinder.TypeName).ToArray(), statement.ScriptReceipt, cancellationToken))).ConfigureAwait(false);
                break;
            }
            case SqlDropDomainExpression drop:
            {
                var definition = _catalog.Domains.FirstOrDefault(domain => domain.Enum is null && domain.Name.Equals(drop.Name, StringComparison.OrdinalIgnoreCase));
                if (definition is null)
                {
                    if (environment.Types.Find(drop.Name) is not null)
                    {
                        throw new SqlExecutionException(SqlDefinitionBinder.NativeCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.NativeTypeDrop, drop.Name));
                    }
                    throw SqlDefinitionBinder.Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecuteDefinitionAsyncSqlPlanning, drop.Name), drop.Location);
                }
                CheckDefinitionOwner(definition.Name, definition.Owner, definition.OwningSchema, statement);
                EnsureNoDependents(SqlDefinitionBinder.DomainKey(drop.Name));
                await SelfCommitAsync(statement, (statement.ScriptReceipt is null ? _catalog.DropDomainAsync(drop.Name, cancellationToken) : _catalog.DropDomainAsync(drop.Name, statement.ScriptReceipt, cancellationToken))).ConfigureAwait(false);
                break;
            }
        }
        // The catalog committed: mandatory binding must finish and report its durable result.
        _definitions.RefreshDefinitions(CancellationToken.None);
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    private SqlCatalogFunction? PreviousFunction(SqlCreateFunctionExpression create)
    {
        var signature = SqlDefinitionBinder.Signature(create.Name,
            create.Parameters.Select(parameter => SqlDefinitionBinder.ResolveType(parameter.DataType, _definitions.Functions, create.Location)));
        return _catalog.Functions.FirstOrDefault(function => function.Signature.Equals(signature, StringComparison.OrdinalIgnoreCase));
    }

    internal (SqlCatalogFunction Previous, SqlCatalogFunction Replacement, SqlBoundTableCache Candidate) PrepareReplacement(
        SqlCreateFunctionExpression create, SqlStatementContext statement, CancellationToken cancellationToken, SqlCatalogFunction? previous = null)
    {
        previous ??= PreviousFunction(create) ?? throw new SqlExecutionException("CS04003", ErrorMessages.FunctionReplacementTransaction);
        CheckDefinitionOwner(previous.Name, previous.Owner, previous.OwningSchema, statement);
        var replacement = SqlDefinitionBinder.Declare(create, _definitions.Functions, _catalog.DefaultCollation,
            statement.ProvisioningSchema, _catalog, previous, cancellationToken);
        string identity = "F:" + previous.Signature;
        EnsureAcyclic(identity, replacement.Dependencies);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { identity };
        var functions = _catalog.Functions;
        var views = _catalog.Views;
        var domains = _catalog.Domains;
        bool added;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            added = false;
            foreach (var caller in functions)
            {
                if (SqlDefinitionBinder.DefinitionDependencies(caller).Any(changed.Contains))
                { added |= changed.Add("F:" + caller.Signature); }
            }
            foreach (var view in views)
            {
                if (view.Dependencies.Any(changed.Contains)) { added |= changed.Add(SqlObjectIdentity.View(view.Schema, view.Name)); }
            }
            foreach (var domain in domains)
            {
                if (SqlDefinitionBinder.DefinitionDependencies(domain).Any(changed.Contains))
                { added |= changed.Add(SqlDefinitionBinder.DomainKey(domain.Name)); }
            }
        } while (added);

        var candidate = _definitions.PrepareReplacement(replacement, changed, cancellationToken);
        var environment = candidate.Functions;
        foreach (var function in environment.Catalog.OfType<SqlExpressionFunction>())
        {
            if (changed.Contains(SqlDefinitionBinder.Key(function)))
            { function.Nesting.Validate(_definitions.ExpressionNestingLimit, create.Body.Location); }
        }
        using (new SqlFunctionNesting.PlanningScope(_definitions.ExpressionNestingLimit))
        { new SqlPlanner(_catalog, null, environment, cancellationToken).ValidateDependentViews(changed); }
        foreach (var table in _catalog.Tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool affected = false;
            foreach (var constraint in table.Constraints)
            {
                if (constraint.CheckExpression is not { } check || !constraint.CheckFunctionCalls.Any(changed.Contains)) { continue; }
                BindPersistedCheck(SqlPersistedExpression.Load(check, table.Name), table, _catalog.DefaultCollation,
                    environment, constraint.CheckFunctionCalls, cancellationToken);
                affected = true;
            }
            foreach (var column in table.Columns)
            {
                if (column.Generation is { } generated && generated.Calls.Any(changed.Contains))
                {
                    BindGeneration(table, FindColumnOrdinal(table, column.Name), _catalog.DefaultCollation,
                        environment, cancellationToken, out _);
                    affected = true;
                }
                if (column.DefaultLiteral is null || !column.DefaultFunctionCalls.Any(changed.Contains)) { continue; }
                BindDefaultExpression(column, column.Name, environment, _catalog.DefaultCollation, cancellationToken);
                affected = true;
            }
            if (affected) { candidate.Get(table, cancellationToken); }
            foreach (var index in _catalog.GetIndexes(table.ObjectId))
            {
                if (index.Predicate is not null && index.PredicateFunctionCalls.Any(changed.Contains))
                { ValidateReplacementIndex(table, index, candidate, statement, cancellationToken); }
            }
        }
        return (previous, replacement, candidate);
    }

    private static void CheckDefinitionOwner(string name, DatabaseObjectOwner owner, string? schema, SqlStatementContext statement, string operation = "DROP")
    {
        if (owner == DatabaseObjectOwner.Schema && !string.Equals(schema, statement.ProvisioningSchema, StringComparison.OrdinalIgnoreCase))
        {
            throw new DatabaseObjectLockedException(name, schema!, operation, new Diagnostic { Code = SqlExecutionException.InsufficientPrivilegeCode });
        }
        if (owner == DatabaseObjectOwner.Adhoc && statement.ProvisioningSchema is not null)
        {
            throw SqlDefinitionBinder.Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CheckDefinitionOwnerSqlPlanning, statement.ProvisioningSchema, name));
        }
    }

    private void EnsureAcyclic(string key, IReadOnlyList<string> dependencies)
    {
        var graph = _catalog.Functions.ToDictionary(function => "F:" + function.Signature, function => SqlDefinitionBinder.DefinitionDependencies(function).ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var domain in _catalog.Domains)
        {
            graph.Add(SqlDefinitionBinder.DomainKey(domain.Name), SqlDefinitionBinder.DefinitionDependencies(domain).ToArray());
        }
        foreach (var view in _catalog.Views)
        { graph[SqlObjectIdentity.View(view.Schema, view.Name)] = view.Dependencies.ToArray(); }
        graph[key] = dependencies.ToArray();
        var pending = new Stack<string>(dependencies);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out string? next))
        {
            if (key.Equals(next, StringComparison.OrdinalIgnoreCase))
            {
                throw SqlDefinitionBinder.Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlDefinitionBinderLoadSqlPlanning, key));
            }
            if (seen.Add(next) && graph.TryGetValue(next, out var children))
            {
                foreach (string child in children)
                {
                    pending.Push(child);
                }
            }
        }
    }

    private void EnsureNoDependents(string key)
    {
        foreach (var view in _catalog.Views)
        {
            if (view.Dependencies.Contains(key, StringComparer.OrdinalIgnoreCase) || view.FunctionCalls.Contains(key, StringComparer.OrdinalIgnoreCase))
            { throw new SqlPlanningException("CS03302", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EngineViewDropDependent, key, view.Schema, view.Name)); }
        }
        foreach (var function in _catalog.Functions)
        {
            if (SqlDefinitionBinder.DefinitionDependencies(function).Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                Dependent($"function '{function.Name}'");
            }
        }
        foreach (var domain in _catalog.Domains)
        {
            if (SqlDefinitionBinder.DefinitionDependencies(domain).Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                Dependent($"domain '{domain.Name}'");
            }
        }
        foreach (var table in _catalog.Tables)
        {
            foreach (var column in table.Columns)
            {
                if (column.DomainName is { } name && key.Equals(SqlDefinitionBinder.DomainKey(name), StringComparison.OrdinalIgnoreCase))
                {
                    Dependent($"column '{table.Schema}.{table.Name}.{column.Name}'");
                }
                if (column.Generation is { } generated)
                {
                    Check(generated.Text, generated.Calls, $"generated column '{table.Schema}.{table.Name}.{column.Name}'");
                }
                if (column.DefaultLiteral is { } text)
                {
                    Check(text, column.DefaultFunctionCalls, $"DEFAULT of '{table.Schema}.{table.Name}.{column.Name}'");
                }
            }
            foreach (var index in _catalog.GetIndexes(table.ObjectId))
            {
                if (index.Predicate is { } predicate) { Check(predicate, index.PredicateFunctionCalls, index.Name); }
            }
            foreach (var check in table.Constraints.Where(constraint => constraint.CheckExpression is not null))
            {
                Check(check.CheckExpression!, check.CheckFunctionCalls, $"CHECK '{check.Name}' on '{table.Schema}.{table.Name}'");
            }
        }

        void Check(string text, IReadOnlyList<string> calls, string subject)
        {
            if (calls.Contains(key, StringComparer.OrdinalIgnoreCase)) { Dependent(subject); }
            if (!key.StartsWith("D:", StringComparison.Ordinal)) { return; }
            var expression = SqlPersistedExpression.Load(text, subject);
            Visit(expression);
            void Visit(SqlExpression node)
            {
                System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
                if (node is SqlCastExpression cast && SqlTypeRules.TrySplit(cast.TargetType, out string name, out _, out _) &&
                    key.Equals(SqlDefinitionBinder.DomainKey(name), StringComparison.OrdinalIgnoreCase)) { Dependent(subject); }
                foreach (var child in SqlPlanner.Children(node)) { Visit(child); }
            }
        }
        void Dependent(string subject) => throw new SqlExecutionException(SqlDefinitionBinder.DependencyCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DefinitionDropDependent, key, subject));
    }
}
