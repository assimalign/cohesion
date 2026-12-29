using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal enum SqlValueSpillMode : byte
{
    Unbound,
    None,
    ValueRuns,
    ValueRunsAndIndexedPartitions,
}

[Flags]
internal enum SqlStatementUsage : byte
{
    None = 0,
    Window = 1,
    SqlFunction = 2,
    // An application's code receives the values themselves, so none may come back from a file.
    KeepsValues = 4,
    View = 8,
    UnknownRead = 16,
    DeferredRead = 32,
    CommonTable = 64,
    // Binding cannot tell what runs. Include adds everything that the catalog holds.
    WholeCatalog = 128,
}

/// <summary>
/// Collects the union of callback dependencies during synchronous binding. The typed
/// binder sees the chosen overload and conversion before folding can erase either.
/// Like SqlFunctionNesting, nested compilations and reentrant statements save and
/// restore their caller. Cached bodies contribute the same summary as a fresh bind.
/// </summary>
[DebuggerDisplay("Statement binding: {Usage}")]
[DebuggerTypeProxy(typeof(SqlStatementBinding.DebugView))]
internal readonly struct SqlStatementBinding : IDisposable
{
    // An ordinary and a cached bind use the same grant. Nested binders inherit
    // it until another statement enters, including a reentrant statement.
    [ThreadStatic] private static long? _budget;
    private readonly long? _previousBudget;
    internal static long StatementMemoryBudget => _budget ?? 64L << 20;

    // Binding an ignored EXISTS output can reach any enclosing evaluator.
    [ThreadStatic] internal static bool IgnoresOutput;
    private readonly bool _previousIgnored;

    [ThreadStatic] private static SqlStatementUsage _usage;
    [ThreadStatic] private static SqlFunctionEnvironment? _environment;
    // Only INSERT SELECT and reusable bodies need table identities. A nested
    // binding contributes its reads when the caller actually reaches it.
    [ThreadStatic] private static HashSet<string>? _tables;
    [ThreadStatic] private static bool _collectTables;
    private readonly HashSet<string>? _previousTables;
    private readonly bool _previousCollectTables;
    private readonly SqlStatementUsage _previous;
    private readonly SqlFunctionEnvironment? _previousEnvironment;

    internal SqlStatementBinding(SqlFunctionEnvironment? functions, bool collectTables = false, long? budget = null)
    {
        _previousIgnored = IgnoresOutput;
        IgnoresOutput = false;
        _previousBudget = _budget;
        _budget = budget ?? _budget;
        _previousTables = _tables;
        _previousCollectTables = _collectTables;
        _tables = null;
        _collectTables = collectTables;
        _previous = _usage;
        _previousEnvironment = _environment;
        _usage = default;
        _environment = functions;
    }

    internal SqlStatementUsage Usage => _usage;

    // What the bound statement keeps. Its reads have decided about its write and
    // must not change the specialization of a cached plain SELECT.
    internal SqlStatementUsage StatementUsage
        => _usage & ~(SqlStatementUsage.UnknownRead | SqlStatementUsage.DeferredRead | SqlStatementUsage.CommonTable);

    internal static bool Collecting => _environment is not null;

    internal static void Include(SqlStatementUsage usage)
    {
        if (_environment is not { } functions) { return; }
        if ((usage & SqlStatementUsage.WholeCatalog) != 0) { usage |= functions.StatementUsage; }
        _usage |= usage;
    }

    internal HashSet<string>? Tables => _tables;
    internal static bool CollectTables => _collectTables;

    // A cached SQL function can outlive a physical owner change on TRUNCATE.
    // Match the catalog's qualified logical identity across such rewrites.
    internal static void Read(SqlCatalogTable table)
    {
        if (_collectTables) { (_tables ??= new(StringComparer.OrdinalIgnoreCase)).Add(SqlObjectIdentity.Table(table.Schema, table.Name)); }
    }

    internal static void Include(SqlStatementUsage usage, HashSet<string>? tables)
    {
        Include(usage);
        if (tables is null) { return; }
        if (_collectTables) { (_tables ??= new(StringComparer.OrdinalIgnoreCase)).UnionWith(tables); }
        else { Include(SqlStatementUsage.UnknownRead); }
    }

    public void Dispose()
    {
        IgnoresOutput = _previousIgnored;
        _budget = _previousBudget;
        _tables = _previousTables;
        _collectTables = _previousCollectTables;
        _usage = _previous;
        _environment = _previousEnvironment;
    }

    internal static SqlValueSpillMode Mode(SqlStatementUsage usage)
        => (usage & SqlStatementUsage.KeepsValues) != 0 ? SqlValueSpillMode.None
            : (usage & SqlStatementUsage.SqlFunction) != 0 ? SqlValueSpillMode.ValueRuns
            : SqlValueSpillMode.ValueRunsAndIndexedPartitions;

    internal static void Function(SqlFunction function)
    {
        if (_environment is { Catalog.HasApplicationFunctions: true }) { Include(UsageOf(function)); }
    }

    internal static SqlStatementUsage UsageOf(SqlFunction function)
    {
        if (SqlStandardLibrary.Contains(function)) { return SqlStatementUsage.None; }
        // Native callbacks can issue SQL, even with no arguments.
        var usage = function is SqlExpressionFunction ? SqlStatementUsage.SqlFunction : SqlStatementUsage.UnknownRead;
        bool keeps = function.ReturnType.Check is not null || function.VariadicParameter is { } variadic && KeepsValue(variadic);
        for (int i = 0; i < function.Parameters.Count && !keeps; i++) { keeps = KeepsValue(function.Parameters[i]); }
        return keeps ? usage | SqlStatementUsage.KeepsValues : usage;

        static bool KeepsValue(SqlType parameter) => parameter.IsPseudo || parameter.Check is not null || parameter.Storage.Type is
            DatabaseType.String or DatabaseType.Character or DatabaseType.Binary or DatabaseType.Json or DatabaseType.JsonBinary;
    }

    internal static void Cast(SqlType target, SqlCast?[] casts, DatabaseType source,
        SqlExpression? syntax, SqlExpressionEvaluator? scope)
    {
        if (_environment is not { } functions) { return; }
        if (target.Check is not null) { Include(SqlStatementUsage.KeepsValues); }
        if (!functions.Types.HasApplicationCasts) { return; }
        for (int i = 0; i < casts.Length; i++)
        {
            if (casts[i] is not { } cast || SqlStandardCasts.Contains(cast)) { continue; }
            if (syntax is not null && scope is not null)
            {
                // Check all alternatives before folding. A deferred resolution
                // failure must still surface at its original evaluation point.
                try
                {
                    if (SqlPartialIndexPredicate.ApplicationConversion(casts, target, syntax, scope) is not null)
                    { Include(SqlStatementUsage.KeepsValues); }
                }
                catch (DatabaseException) { Include(SqlStatementUsage.WholeCatalog); }
                return;
            }

            // Synthetic conversions (set operands, join keys and assignments)
            // may have only a storage type. Late inputs can select any slot.
            if (source == DatabaseType.Null || target.Storage.ElementType is not null || i == (int)source)
            { Include(SqlStatementUsage.KeepsValues); return; }
        }
    }

    internal static void Assignment(SqlCatalogColumn column, DatabaseType source, string? sourceDomain, bool checkDomain = true)
    {
        if (_environment is not { } functions) { return; }
        var types = functions.Types;
        var domain = column.DomainName is { } name ? types.Find(name) : null;
        if (checkDomain && column.DomainName is not null)
        {
            if (domain is null) { Include(SqlStatementUsage.WholeCatalog); }
            else if (domain.Check is not null) { Include(SqlStatementUsage.KeepsValues); }
        }
        if (!types.HasApplicationCasts) { return; }
        var target = domain ?? SqlType.ForStorage(column.Type);
        var from = sourceDomain is null ? null : types.Find(sourceDomain);
        if (source is DatabaseType.Null or DatabaseType.Array)
        {
            foreach (var candidate in types.ResolveCasts(from, target))
            {
                if (candidate is { Context: not SqlCastContext.Explicit } && !SqlStandardCasts.Contains(candidate))
                { Include(SqlStatementUsage.KeepsValues); break; }
            }
        }
        else if (types.ResolveCast(from, source, target) is { Context: not SqlCastContext.Explicit } conversion &&
            !SqlStandardCasts.Contains(conversion))
        { Include(SqlStatementUsage.KeepsValues); }
    }

    // What the statement bound so far can read rows of the table, or it cannot tell. The source of an
    // INSERT takes a subquery that runs with its rows for a read of any table.
    internal static bool MayRead(SqlCatalogTable table)
        => (_usage & SqlStatementUsage.DeferredRead) != 0 || Reads(table);

    // The same for SET and RETURNING, where such a subquery reads the tables it names.
    internal static bool Reads(SqlCatalogTable table)
        => !_collectTables || (_usage & (SqlStatementUsage.KeepsValues | SqlStatementUsage.WholeCatalog | SqlStatementUsage.UnknownRead)) != 0
            || _tables?.Contains(SqlObjectIdentity.Table(table.Schema, table.Name)) == true;

    internal bool CanStream(SqlInsertSelectPlan insert)
        => !insert.HoldsConflicts && !MayRead(insert.Table)
            && SqlPlanExecutor.StatementInput(insert.Source) is SqlSelectPlan or SqlSystemViewPlan or SqlConstantPlan
                or SqlJoinPlan or SqlGroupPlan or SqlSetOperationPlan or SqlWindowAggregatePlan or SqlDistinctOnPlan;

    // Stored expressions belong to a table version, not the SELECT's expression
    // scopes. Include only defaults and domain checks that the write can evaluate.
    // A write whose parts are not known here counts the whole catalog.
    internal static void Write(SqlPlan plan, SqlBoundTableCache? definitions, SqlCatalog catalog)
    {
        SqlCatalogTable table;
        IReadOnlyList<int>? inserted = null;
        IReadOnlyList<(int Ordinal, SqlBoundExpression Value)>? updated = null;
        switch (plan)
        {
            case SqlInsertSelectPlan insert when insert.OnConflict is not { DoUpdate: true }
                || !catalog.HasIncomingReferences(insert.Table, changingUpdates: true):
                table = insert.Table;
                inserted = insert.TargetOrdinals;
                updated = insert.OnConflict?.Assignments;
                break;
            case SqlUpdatePlan update when !catalog.HasIncomingReferences(update.Table, changingUpdates: true):
                table = update.Table;
                updated = update.Assignments;
                break;
            default:
                // Branch-dependent writes, cascades and action-specific defaults.
                Include(SqlStatementUsage.WholeCatalog);
                return;
        }
        if (catalog.ContainsPartialIndex(table.ObjectId)) { Include(SqlStatementUsage.WholeCatalog); return; }
        if (definitions?.PreparedTable(table) is not { } bound)
        {
            // Never force a lazy stored expression to bind earlier for this optimization.
            if (inserted is null || table.HasGeneratedColumns) { Include(SqlStatementUsage.WholeCatalog); return; }
            foreach (var constraint in table.Constraints)
            { if (constraint.Kind == SqlCatalogConstraintKind.Check) { Include(SqlStatementUsage.WholeCatalog); return; } }
            for (int column = 0; column < table.Columns.Count; column++)
            {
                if (table.Columns[column].DomainName is not null || table.Columns[column].DefaultLiteral is not null && UsesDefault(column))
                { Include(SqlStatementUsage.WholeCatalog); return; }
            }
            return;
        }
        for (int i = 0; i < bound.Checks.Count; i++)
        {
            var check = bound.Checks[i];
            Include(check.Bound is SqlBoundFailure ? SqlStatementUsage.WholeCatalog : check.StatementUsage);
        }
        if (bound.Generated is not null)
        {
            foreach (var generated in bound.Generated) { Include(generated.StatementUsage); }
        }
        for (int column = 0; column < table.Columns.Count; column++)
        {
            if ((inserted is not null || table.Columns[column].Generation is not null || Update(column) is not null) &&
                bound.DomainAt(column) is { } domain)
            {
                if (domain.Unresolved is not null) { Include(SqlStatementUsage.WholeCatalog); }
                else if (domain.Check is not null) { Include(SqlStatementUsage.KeepsValues); }
            }
            if (UsesDefault(column))
            {
                Include(bound.DefaultValues[column] switch
                {
                    SqlBoundDefault value => value.StatementUsage,
                    SqlBoundConstant constant => constant.DefaultStatementUsage,
                    SqlBoundFailure => SqlStatementUsage.WholeCatalog,
                    _ => default,
                });
            }
        }

        // A new row takes the default of each column that the INSERT does not name.
        bool UsesDefault(int column)
        {
            bool named = inserted is null;
            for (int i = 0; !named && i < inserted!.Count; i++) { named = inserted[i] == column; }
            return !named || Update(column) is SqlBoundDefaultItem;
        }

        SqlBoundExpression? Update(int column)
        {
            for (int i = 0; i < updated?.Count; i++) { if (updated[i].Ordinal == column) { return updated[i].Value; } }
            return null;
        }
    }

    private sealed class DebugView { public DebugView(SqlStatementBinding value) { } }
}
