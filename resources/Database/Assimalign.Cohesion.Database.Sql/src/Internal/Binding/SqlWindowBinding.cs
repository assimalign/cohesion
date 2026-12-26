using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

[Flags]
internal enum SqlWindowUsage : byte
{
    None = 0,
    Window = 1,
    SqlFunction = 2,
    KeepBase = 4,
    View = 8,
    UnknownRead = 16,
    DeferredRead = 32,
    CommonTable = 64,
}

/// <summary>
/// Collects the union of callback dependencies during synchronous binding. The typed
/// binder sees the chosen overload and conversion before folding can erase either.
/// Like SqlFunctionNesting, nested compilations and reentrant statements save and
/// restore their caller. Cached bodies contribute the same summary as a fresh bind.
/// </summary>
[DebuggerDisplay("Window binding: {Usage}")]
[DebuggerTypeProxy(typeof(SqlWindowBinding.DebugView))]
internal readonly struct SqlWindowBinding : IDisposable
{
    [ThreadStatic] private static SqlWindowUsage _usage;
    [ThreadStatic] private static SqlFunctionEnvironment? _environment;
    // Only INSERT SELECT and reusable bodies need table identities. A nested
    // binding contributes its reads when the caller actually reaches it.
    [ThreadStatic] private static HashSet<string>? _tables;
    [ThreadStatic] private static bool _collectTables;
    private readonly HashSet<string>? _previousTables;
    private readonly bool _previousCollectTables;
    private readonly SqlWindowUsage _previous;
    private readonly SqlFunctionEnvironment? _previousEnvironment;

    internal SqlWindowBinding(SqlFunctionEnvironment? functions, bool collectTables = false)
    {
        _previousTables = _tables;
        _previousCollectTables = _collectTables;
        _tables = null;
        _collectTables = collectTables;
        _previous = _usage;
        _previousEnvironment = _environment;
        _usage = default;
        _environment = functions;
    }

    internal SqlWindowUsage Usage => _usage;
    internal static bool Collecting => _environment is not null;

    internal static void Include(SqlWindowUsage usage)
    {
        if (_environment is not null) { _usage |= usage; }
    }

    internal HashSet<string>? Tables => _tables;
    internal static bool CollectTables => _collectTables;

    // A cached SQL function can outlive a physical owner change on TRUNCATE.
    // Match the catalog's qualified logical identity across such rewrites.
    internal static void Read(SqlCatalogTable table)
    {
        if (_collectTables) { (_tables ??= new(StringComparer.OrdinalIgnoreCase)).Add(SqlObjectIdentity.Table(table.Schema, table.Name)); }
    }

    internal static void Include(SqlWindowUsage usage, HashSet<string>? tables)
    {
        Include(usage);
        if (tables is null) { return; }
        if (_collectTables) { (_tables ??= new(StringComparer.OrdinalIgnoreCase)).UnionWith(tables); }
        else { Include(SqlWindowUsage.UnknownRead); }
    }

    public void Dispose()
    {
        _tables = _previousTables;
        _collectTables = _previousCollectTables;
        _usage = _previous;
        _environment = _previousEnvironment;
    }

    internal static SqlValueSpillMode Mode(SqlWindowUsage usage)
        => (usage & SqlWindowUsage.KeepBase) != 0 ? SqlValueSpillMode.None
            : (usage & SqlWindowUsage.SqlFunction) != 0 ? SqlValueSpillMode.ValueRuns
            : SqlValueSpillMode.ValueRunsAndIndexedPartitions;

    internal static bool ReferenceParameter(SqlType parameter) => parameter.IsPseudo || parameter.Storage.Type is
        DatabaseType.String or DatabaseType.Character or DatabaseType.Binary or DatabaseType.Json or DatabaseType.JsonBinary;

    internal static void Function(SqlFunction function)
    {
        if (_environment is not { Catalog.HasApplicationFunctions: true } || SqlStandardLibrary.Contains(function)) { return; }
        if (function is SqlExpressionFunction) { Include(SqlWindowUsage.SqlFunction); }
        else { Include(SqlWindowUsage.UnknownRead); } // Native callbacks can issue SQL, even with no arguments.
        if (function.ReturnType.Check is not null ||
            function.VariadicParameter is { } variadic && (ReferenceParameter(variadic) || variadic.Check is not null))
        { Include(SqlWindowUsage.KeepBase); }
        for (int i = 0; i < function.Parameters.Count; i++)
        {
            var parameter = function.Parameters[i];
            if (ReferenceParameter(parameter) || parameter.Check is not null) { Include(SqlWindowUsage.KeepBase); break; }
        }
    }

    internal static void Cast(SqlType target, SqlCast?[] casts, DatabaseType source,
        SqlExpression? syntax, SqlExpressionEvaluator? scope)
    {
        if (_environment is not { } functions) { return; }
        if (target.Check is not null) { Include(SqlWindowUsage.KeepBase); }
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
                    { Include(SqlWindowUsage.KeepBase); }
                }
                catch (DatabaseException) { Include(SqlWindowUsage.KeepBase); }
                return;
            }

            // Synthetic conversions (set operands, join keys and assignments)
            // may have only a storage type. Late inputs can select any slot.
            if (source == DatabaseType.Null || target.Storage.ElementType is not null || i == (int)source)
            { Include(SqlWindowUsage.KeepBase); return; }
        }
    }

    internal static void Assignment(SqlCatalogColumn column, DatabaseType source, string? sourceDomain, bool checkDomain = true)
    {
        if (_environment is not { } functions) { return; }
        var types = functions.Types;
        var domain = column.DomainName is { } name ? types.Find(name) : null;
        if (checkDomain && column.DomainName is not null && (domain is null || domain.Check is not null)) { Include(SqlWindowUsage.KeepBase); }
        if (!types.HasApplicationCasts) { return; }
        var target = domain ?? SqlType.ForStorage(column.Type);
        var from = sourceDomain is null ? null : types.Find(sourceDomain);
        if (source is DatabaseType.Null or DatabaseType.Array)
        {
            foreach (var candidate in types.ResolveCasts(from, target))
            {
                if (candidate is { Context: not SqlCastContext.Explicit } && !SqlStandardCasts.Contains(candidate))
                { Include(SqlWindowUsage.KeepBase); break; }
            }
        }
        else if (types.ResolveCast(from, source, target) is { Context: not SqlCastContext.Explicit } conversion &&
            !SqlStandardCasts.Contains(conversion))
        { Include(SqlWindowUsage.KeepBase); }
    }

    // What the statement bound so far can read rows of the table, or it cannot tell. The source of an
    // INSERT takes a subquery that runs with its rows for a read of any table.
    internal static bool MayRead(SqlCatalogTable table)
        => (_usage & SqlWindowUsage.DeferredRead) != 0 || Reads(table);

    // The same for SET and RETURNING, where such a subquery reads the tables it names.
    internal static bool Reads(SqlCatalogTable table)
        => !_collectTables || (_usage & (SqlWindowUsage.KeepBase | SqlWindowUsage.UnknownRead)) != 0
            || _tables?.Contains(SqlObjectIdentity.Table(table.Schema, table.Name)) == true;

    internal bool CanStream(SqlInsertSelectPlan insert)
        => !insert.HoldsConflicts && !MayRead(insert.Table)
            && SqlPlanExecutor.StatementInput(insert.Source) is SqlSelectPlan or SqlSystemViewPlan or SqlConstantPlan
                or SqlJoinPlan or SqlGroupPlan or SqlSetOperationPlan or SqlWindowAggregatePlan or SqlDistinctOnPlan;

    // Stored expressions belong to a table version, not the SELECT's expression
    // scopes. Include only defaults and domain checks that the write can evaluate.
    internal static void Write(SqlPlan plan, SqlBoundTableCache? definitions, SqlCatalog catalog)
    {
        SqlCatalogTable table;
        IReadOnlyList<int>? inserted = null;
        IReadOnlyList<(int Ordinal, SqlBoundExpression Value)>? updated = null;
        switch (plan)
        {
            case SqlInsertSelectPlan insert when insert.OnConflict is null:
                table = insert.Table;
                inserted = insert.TargetOrdinals;
                break;
            case SqlUpdatePlan update when !catalog.HasIncomingReferences(update.Table, changingUpdates: true):
                table = update.Table;
                updated = update.Assignments;
                break;
            default:
                // Branch-dependent writes, cascades and action-specific defaults.
                Include(SqlWindowUsage.KeepBase);
                return;
        }
        if (catalog.ContainsPartialIndex(table.ObjectId)) { Include(SqlWindowUsage.KeepBase); return; }
        if (definitions?.PreparedTable(table) is not { } bound)
        {
            // Never force a lazy stored expression to bind earlier for this optimization.
            if (inserted is null || table.HasGeneratedColumns) { Include(SqlWindowUsage.KeepBase); return; }
            foreach (var constraint in table.Constraints)
            { if (constraint.Kind == SqlCatalogConstraintKind.Check) { Include(SqlWindowUsage.KeepBase); return; } }
            foreach (var column in table.Columns)
            { if (column.DomainName is not null || column.DefaultLiteral is not null) { Include(SqlWindowUsage.KeepBase); return; } }
            return;
        }
        for (int i = 0; i < bound.Checks.Count; i++)
        {
            var check = bound.Checks[i];
            Include(check.Bound is SqlBoundFailure ? SqlWindowUsage.KeepBase : check.WindowUsage);
        }
        if (bound.Generated is not null)
        {
            foreach (var generated in bound.Generated) { Include(generated.WindowUsage); }
        }
        for (int column = 0; column < table.Columns.Count; column++)
        {
            bool assigned = inserted is not null || table.Columns[column].Generation is not null;
            bool useDefault = inserted is not null;
            if (inserted is not null)
            {
                for (int i = 0; i < inserted.Count; i++)
                { if (inserted[i] == column) { useDefault = false; break; } }
            }
            if (updated is not null)
            {
                for (int i = 0; i < updated.Count; i++)
                {
                    if (updated[i].Ordinal != column) { continue; }
                    assigned = true;
                    useDefault = updated[i].Value is SqlBoundDefaultItem;
                    break;
                }
            }
            if (assigned && bound.DomainAt(column) is { } domain && (domain.Check is not null || domain.Unresolved is not null))
            { Include(SqlWindowUsage.KeepBase); }
            if (useDefault)
            {
                Include(bound.DefaultValues[column] switch
                {
                    SqlBoundDefault value => value.WindowUsage,
                    SqlBoundConstant constant => constant.DefaultWindowUsage,
                    SqlBoundFailure => SqlWindowUsage.KeepBase,
                    _ => default,
                });
            }
        }
    }

    private sealed class DebugView { public DebugView(SqlWindowBinding value) { } }
}
