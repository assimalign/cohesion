using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal enum SqlValueSpillMode : byte
{
    None,
    ValueRuns,
    ValueRunsAndIndexedPartitions,
}

/// <summary>
/// The database's bound table versions: successful bindings of a version's persisted CHECKs and
/// DEFAULTs are shared by validated writes.
/// </summary>
/// <remarks>
/// <para>
/// The key is the <see cref="SqlCatalogTable"/> instance itself. Catalog table descriptions are
/// immutable, and every DDL that changes a table's columns or constraints publishes a new
/// instance — <c>ALTER TABLE ADD/DROP CONSTRAINT</c>, <c>ADD/DROP COLUMN</c>, and <c>DROP</c> then
/// <c>CREATE</c> of the same name — so a changed definition is a new key and can never be served
/// a stale binding. Entries for replaced versions are collected with them.
/// </para>
/// <para>
/// The database binds every table when it opens (<see cref="BindCatalog"/>), so a persisted
/// definition that does not load fails the open, naming its table and constraint or column, and
/// never a later write. Each DDL binds the version it publishes before the statement completes.
/// A version that reaches a statement unbound, such as a table a test created through the
/// catalog directly, is bound on first use.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlBoundTableCache")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundTableCache.DebugView))]
internal sealed class SqlBoundTableCache
{
    // Per-database test seams: no public option, global state, or ordinary-statement counters.
    internal bool ForceSelectRetentionBasePath { get; set; }
    internal Action<string, bool, int>? ObserveSelectRetention { get; set; }

    internal int ExpressionNestingLimit { get; init; } = SqlQueryParserOptions.DefaultExpressionNestingLimit;
    internal bool HasQueryFunctions => _state.HasQueryFunctions;
    internal bool CurrentGenerationMatches => _state.IsCurrent;
    internal long StatementMemoryBudget { get; init; } = 64L * 1024 * 1024;
    private readonly SqlCatalog _catalog;
    private readonly SqlFunctionEnvironment _native;
    private readonly SqlCompiledSchema? _appliedDeclaration;
    private readonly object _sync;
    private CacheState _state;
    private SqlBindingEntry<CacheState>? _pending;
    private long _bindCount;
    private int _validationWalkCount;

    // The required open-time binding pass is separate from repeat Build validation.
    internal int ValidationWalkCount => Volatile.Read(ref _validationWalkCount);

    /// <summary>Initializes an empty cache over a catalog.</summary>
    /// <param name="catalog">The catalog whose table versions are bound.</param>
    /// <param name="functions">
    /// The engine's function catalog and the database, which persisted definitions bind against and
    /// every statement of the database plans with; the standard library alone when null.
    /// </param>
    /// <param name="cancellationToken">The opening operation's token for definition binding.</param>
    internal SqlBoundTableCache(SqlCatalog catalog, SqlFunctionEnvironment? functions = null, CancellationToken cancellationToken = default)
    {
        _sync = new();
        _catalog = catalog;
        _native = functions ?? SqlFunctionEnvironment.Standard;
        if (catalog.SchemaState is { } applied)
        {
            try
            {
                var declaration = SqlCompiledSchemaSerializer.Deserialize(applied.CanonicalDocument);
                if (declaration.Hash == applied.ContentHash) { _appliedDeclaration = declaration; }
            }
            catch (Exception failure) when (failure is DatabaseException or System.Text.Json.JsonException or ArgumentException)
            {
                // A malformed marker is never authority for an old domain definition.
            }
        }
        _state = Load(cancellationToken);
        PrepareDefinitions(_state, cancellationToken);
    }

    /// <summary>
    /// Gets the engine's function catalog and the database: what a statement of the database
    /// resolves its calls against, and what the bound CHECK predicates were bound against.
    /// </summary>
    internal SqlFunctionEnvironment NativeFunctions => _native;

    internal SqlFunctionEnvironment Functions => Volatile.Read(ref _state).Functions;
    internal SqlValueSpillMode ValueSpillMode => Volatile.Read(ref _state).ValueSpillMode;
    internal bool CanSpillValues => ValueSpillMode != SqlValueSpillMode.None;

    internal SqlFunctionEnvironment CaptureFunctions(out SqlValueSpillMode valueSpillMode)
    {
        var state = Volatile.Read(ref _state);
        valueSpillMode = state.ValueSpillMode;
        return state.Functions;
    }

    // Metadata loading never executes application code. Body compilation happens per entry,
    // after publication, so a statement needing no such body never waits for its compiler.
    internal void EnsureDefinitions(CancellationToken cancellationToken)
    {
        while (Volatile.Read(ref _pending) is { } pending)
        {
            var state = pending.Get(cancellationToken);
            lock (_sync)
            {
                if (ReferenceEquals(_pending, pending))
                {
                    Volatile.Write(ref _state, state);
                    Volatile.Write(ref _pending, null);
                }
            }
        }
    }

    private SqlBoundTableCache(SqlBoundTableCache source, CacheState state)
    {
        // The statement and the database access the same validation entries.
        // Keep their lock and the database-wide binding counters shared.
        _sync = source._sync;
        _catalog = source._catalog;
        _appliedDeclaration = source._appliedDeclaration;
        _native = source._native;
        _state = state;
        ExpressionNestingLimit = source.ExpressionNestingLimit;
        StatementMemoryBudget = source.StatementMemoryBudget;
        ObserveSelectRetention = source.ObserveSelectRetention;
        ForceSelectRetentionBasePath = source.ForceSelectRetentionBasePath;
    }

    // Readers and writers retain the same set of CHECKs, DEFAULTs and predicates
    // as the immutable overloads used to plan their statement.
    internal SqlBoundTableCache ForStatement()
    {
        var state = Volatile.Read(ref _state);
        return state.StatementBindings ?? this;
    }

    internal SqlBoundTableCache PrepareReplacement(SqlCatalogFunction replacement, HashSet<string> changed, CancellationToken token)
    {
        var functions = _catalog.Functions.Select(item =>
            item.Signature.Equals(replacement.Signature, StringComparison.OrdinalIgnoreCase) ? replacement : item).ToArray();
        var environment = SqlDefinitionBinder.Load(functions, _catalog.Domains, _catalog.DefaultCollation, _native, token, _catalog, changed);
        var state = new CacheState(this, environment);
        PrepareDefinitions(state, token);
        return state.StatementBindings!;
    }

    internal SqlBoundTableCache PrepareEnum(SqlCatalogDomain previous, SqlCatalogDomain replacement, CancellationToken token)
    {
        var domains = _catalog.Domains.Select(item => ReferenceEquals(item, previous) ? replacement : item).ToArray();
        var environment = SqlDefinitionBinder.Load(_catalog.Functions, domains, _catalog.DefaultCollation, _native, token, _catalog);
        var state = new CacheState(this, environment);
        PrepareDefinitions(state, token);
        return state.StatementBindings!;
    }

    internal void Publish(SqlBoundTableCache candidate) => Volatile.Write(ref _state, candidate._state);

    internal void RefreshDefinitions(CancellationToken cancellationToken)
    {
        lock (_sync) { Volatile.Write(ref _pending, new SqlBindingEntry<CacheState>(Load)); }
        EnsureDefinitions(cancellationToken);
        PrepareDefinitions(Volatile.Read(ref _state), cancellationToken);
    }

    private CacheState Load(CancellationToken cancellationToken)
        => new(this, SqlDefinitionBinder.Load(_catalog, _native, cancellationToken));

    private void PrepareDefinitions(CacheState state, CancellationToken cancellationToken)
    {
        var functions = state.Functions;
        foreach (var function in functions.Catalog.OfType<SqlExpressionFunction>())
        {
            function.PrepareBody(_catalog.DefaultCollation, cancellationToken);
        }
        foreach (var type in functions.Types)
        {
            if (type.Check is SqlExpressionFunction check)
            { check.PrepareBody(_catalog.DefaultCollation, cancellationToken); }
        }
    }

    private CacheState GetState(CancellationToken cancellationToken)
    {
        EnsureDefinitions(cancellationToken);
        return Volatile.Read(ref _state);
    }

    /// <summary>
    /// Gets how many table versions this cache has bound. Binding is the only place the engine
    /// parses persisted catalog text, which lets tests prove the write path parses nothing.
    /// </summary>
    internal long BindCount => Interlocked.Read(ref _bindCount);

    /// <summary>Gets the bound form of a table version, binding it on first use.</summary>
    /// <param name="table">The table version.</param>
    /// <param name="cancellationToken">The binding operation's token, never retained by the cached tree.</param>
    /// <returns>The bound table version.</returns>
    /// <exception cref="DatabaseException">A persisted definition of the table does not load.</exception>
    /// <exception cref="InsufficientExecutionStackException">
    /// The calling thread has too little stack left to read a definition back
    /// (<see cref="SqlPersistedExpression.OutOfStack"/>); inside a statement the session reports it
    /// as <c>CS05004</c>.
    /// </exception>
    internal SqlBoundTable Get(SqlCatalogTable table, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        return GetState(cancellationToken).Get(table, cancellationToken);
    }

    internal SqlBoundTable? PreparedTable(SqlCatalogTable table)
        => Volatile.Read(ref _state).Bound.TryGetValue(table, out var entry) ? entry.Value : null;

    // Only referential-write closure discovery needs a catalog-wide precheck. Cache
    // it by both function environment and DDL generation, and never wait for an
    // unrelated binding. An unknown entry conservatively enables the targeted walk.
    internal bool MayHaveJsonWrites(CancellationToken cancellationToken)
    {
        var state = GetState(cancellationToken);
        ulong generation = _catalog.DdlGeneration;
        if (Volatile.Read(ref state.JsonWrites) is { } cached && cached.Generation == generation) { return cached.Used; }
        bool used = false;
        foreach (var table in _catalog.Tables)
        {
            if (!state.Bound.TryGetValue(table, out var entry) || entry.Value is not { } bound ||
                bound.WritesJsonPath || bound.DefaultsUseJsonPath)
            { used = true; break; }
            var indexes = _catalog.GetPlanningIndexes(table.ObjectId);
            for (int index = 0; index < indexes.Count; index++)
            { if (indexes[index].Predicate is not null) { used = true; break; } }
            if (used) { break; }
        }
        Volatile.Write(ref state.JsonWrites, new JsonWriteUsage(generation, used));
        return used;
    }

    internal SqlBoundExpression GetIndexPredicate(SqlCatalogTable table, SqlCatalogIndex index, CancellationToken cancellationToken = default)
    {
        var state = GetState(cancellationToken);
        var bound = state.IndexPredicates.GetValue(table, static _ => new()).GetValue(index, _ =>
            new(token =>
            {
                var predicate = SqlPartialIndexPredicate.Bind(table, index, _catalog.DefaultCollation, state.Functions, token);
                return predicate;
            })).Get(cancellationToken);
        if (bound is SqlBoundFailure) { Volatile.Write(ref state.HasUnresolvedIndexPredicates, true); }
        return bound;
    }

    internal void EnsureIndexPredicatesResolved(SqlCatalogTable table, CancellationToken cancellationToken)
    {
        // The normal path stays a flag read. An unresolved generation must still leave
        // tables without partial indexes out of validation, including after unrelated DDL.
        var state = Volatile.Read(ref _state);
        if (!Volatile.Read(ref state.HasUnresolvedIndexPredicates)) { return; }
        if (!_catalog.GetIndexes(table.ObjectId).Any(static index => index.Predicate is not null)) { return; }
        if (GetValidation(cancellationToken).IndexPredicates is { } predicates && predicates.TryGetValue(table, out var unresolved))
        { unresolved.Raise(); }
    }

    // DDL has already evaluated immutable defaults before its first mutation. Retain
    // those exact bindings instead of folding them again while publishing this version.
    internal SqlBoundTable GetDeclared(SqlCatalogTable table, IReadOnlyList<SqlBoundExpression?> defaults, CancellationToken cancellationToken)
    {
        var state = GetState(cancellationToken);
        var entry = new SqlBindingEntry<SqlBoundTable>(Bind(table, state.Functions, cancellationToken, defaults));
        return state.Bound.GetValue(table, _ => entry).Get(cancellationToken);
    }

    /// <summary>
    /// Registers the version a catalog mutation published, reusing the bindings of the version
    /// it was derived from when the published one carries the very same column instances, the same
    /// dropped column ordinals and a subset of the same constraint instances — a column appended by the catalog's own copy
    /// of a definition this cache already bound, or a dropped constraint. Anything else binds.
    /// </summary>
    /// <param name="published">The table version the catalog published.</param>
    /// <param name="source">The bound version it was derived from.</param>
    /// <param name="cancellationToken">The operation's token if the published version needs binding.</param>
    /// <returns>The bound published version.</returns>
    /// <exception cref="DatabaseException">A persisted definition of the table does not load.</exception>
    internal SqlBoundTable Adopt(SqlCatalogTable published, SqlCatalogTable source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(published);
        ArgumentNullException.ThrowIfNull(source);
        var state = GetState(cancellationToken);
        if (state.Bound.TryGetValue(published, out var existing))
        {
            return existing.Get(cancellationToken);
        }

        if (!state.Bound.TryGetValue(source, out var entry) || entry.Value is not { } bound || !SameColumns(published, source) ||
            !published.Constraints.All(constraint => source.Constraints.Any(candidate => ReferenceEquals(candidate, constraint))))
        {
            return state.Get(published, cancellationToken);
        }

        var checks = new List<SqlBoundCheck>();
        foreach (var constraint in published.Constraints)
        {
            if (constraint.Kind == SqlCatalogConstraintKind.Check)
            {
                checks.Add(bound.GetCheck(constraint));
            }
        }

        var adopted = new SqlBindingEntry<SqlBoundTable>(new SqlBoundTable(published, checks.ToArray(), bound.DefaultValues, _catalog.DefaultCollation, bound.Domains, bound.MissingValues, bound.Generated));
        return state.Bound.GetValue(published, _ => adopted).Get(cancellationToken);
    }

    /// <summary>Whether a table version is already bound, without binding it.</summary>
    /// <param name="table">The table version.</param>
    /// <returns><see langword="true"/> when the version is bound.</returns>
    internal bool IsBound(SqlCatalogTable table)
        => Volatile.Read(ref _state).Bound.TryGetValue(table, out var entry) && entry.Value is not null;

    private static bool SameColumns(SqlCatalogTable left, SqlCatalogTable right)
    {
        if (left.Columns.Count != right.Columns.Count || !left.DroppedColumnOrdinals.SequenceEqual(right.DroppedColumnOrdinals))
        {
            return false;
        }

        for (int ordinal = 0; ordinal < left.Columns.Count; ordinal++)
        {
            if (!ReferenceEquals(left.Columns[ordinal], right.Columns[ordinal]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Binds every table the catalog holds; called when the database opens.</summary>
    /// <param name="cancellationToken">The opening operation's token.</param>
    /// <exception cref="DatabaseException">
    /// A persisted definition does not load, or the opening thread has too little stack left to
    /// read one back.
    /// </exception>
    internal void BindCatalog(CancellationToken cancellationToken = default)
    {
        try
        {
            GetValidation(cancellationToken, countWalk: false);
            foreach (var table in _catalog.Tables)
            {
                foreach (var index in _catalog.GetIndexes(table.ObjectId))
                { if (index.Predicate is not null) { GetIndexPredicate(table, index, cancellationToken); } }
            }
            new SqlPlanner(_catalog, null, Functions, cancellationToken).BindViews();
        }
        catch (InsufficientExecutionStackException exception)
        {
            // Only the open knows that a larger stack is the remedy (#1151).
            string message = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CatalogStackInsufficient, exception.Message);
            throw new DatabaseException(message, [new Diagnostic
            {
                Code = SqlEvaluationException.StatementTooComplexCode,
                Message = message,
                Severity = DiagnosticSeverity.Error,
            }], exception);
        }
    }

    private Validation ValidateCatalog(CacheState state, CancellationToken cancellationToken, SqlJointMigrationPlan? preparation = null)
    {
        SqlUnresolvedDefinition? definition = null;
        SqlUnresolvedDomain? unresolvedDomain = null;
        Dictionary<SqlCatalogTable, SqlBoundFailure>? unresolvedIndexes = null;
        foreach (var function in state.Functions.Catalog.OfType<SqlExpressionFunction>())
        {
            if (function.Unresolved is { } reason) { definition ??= new SqlUnresolvedDefinition("SQL function '" + function.Name + "'", function.Name, reason); }
        }
        foreach (var type in state.Functions.Types)
        {
            if (type.Check is SqlExpressionFunction { Unresolved: { } reason }) { definition ??= new SqlUnresolvedDefinition("SQL domain '" + type.Name + "'", type.Name, reason); }
        }
        // A reserved joint job keeps its old definitions published. Build checks the
        // complete target plus untouched objects; sessions still bind the live catalog.
        // Never store target validation in the live-generation cache.
        var tables = preparation is null ? _catalog.Tables : _catalog.Tables.Where(table =>
            !preparation.Tables.Any(item => item.Previous?.ObjectId == table.ObjectId) &&
            !preparation.Dropped.Any(dropped => dropped.ObjectId == table.ObjectId))
            .Concat(preparation.Tables.Select(item => item.Shape));
        foreach (var table in tables)
        {
            var bound = state.Get(table, cancellationToken);
            foreach (var column in table.Columns)
            {
                if (column.DefaultLiteral is not { } text) { continue; }
                var expression = SqlPersistedExpression.Load(text, "DEFAULT");
                if (SqlSequenceDefault.IsCandidate(expression))
                {
                    SqlSequenceDefault.ValidateIdentity(expression, column.DefaultFunctionCalls);
                    continue;
                }
                var scope = new SqlExpressionEvaluator([], null, defaultCollation: _catalog.DefaultCollation, functions: state.Functions);
                SqlDefinitionBinder.PinCalls(expression, scope, column.DefaultFunctionCalls);
                if (SqlDefinitionBinder.HasUnavailableCall(expression, scope))
                {
                    definition ??= new SqlUnresolvedDefinition("DEFAULT of '" + table.Name + "." + column.Name + "'", text, "which this engine does not register");
                }
            }
            foreach (var check in bound.Checks)
            {
                definition ??= check.Unresolved;
            }
            foreach (var index in preparation?.Tables.FirstOrDefault(item => ReferenceEquals(item.Shape, table))?.Indexes
                ?? _catalog.GetIndexes(table.ObjectId))
            {
                if (index.Predicate is not null && GetIndexPredicate(table, index, cancellationToken) is SqlBoundFailure failure)
                {
                    (unresolvedIndexes ??= new())[table] = failure;
                    definition ??= new SqlUnresolvedDefinition(index.Name, index.Predicate, ErrorMessages.PartialPredicateUnavailable);
                }
            }
            foreach (var domain in bound.Domains)
            {
                unresolvedDomain ??= domain.Unresolved;
            }
        }

        if (preparation is null) { Volatile.Write(ref state.HasUnresolvedIndexPredicates, unresolvedIndexes is not null); }
        return new Validation(definition, unresolvedDomain, unresolvedIndexes);
    }

    internal (SqlUnresolvedDefinition? Definition, SqlUnresolvedDomain? Domain) FindUnresolvedPreparation(
        SqlJointMigrationPlan preparation, CancellationToken cancellationToken)
    {
        var validation = ValidateCatalog(GetState(cancellationToken), cancellationToken, preparation);
        return (validation.Definition, validation.Domain);
    }

    private Validation GetValidation(CancellationToken cancellationToken, bool countWalk = true)
    {
        var state = GetState(cancellationToken);
        ulong generation = _catalog.DdlGeneration;
        SqlBindingEntry<Validation> entry;
        lock (_sync)
        {
            if (state.Validation is null || state.ValidatedGeneration != generation)
            {
                state.ValidatedGeneration = generation;
                state.Validation = new SqlBindingEntry<Validation>(token =>
                {
                    if (countWalk) { state.RecordValidationWalk(); }
                    PrepareDefinitions(state, token);
                    return ValidateCatalog(state, token);
                });
            }
            entry = state.Validation;
        }
        return entry.Get(cancellationToken);
    }

    private SqlBoundTable Bind(SqlCatalogTable table, SqlFunctionEnvironment functions, CancellationToken cancellationToken,
        IReadOnlyList<SqlBoundExpression?>? declaredDefaults = null)
    {
        Interlocked.Increment(ref _bindCount);
        string tableName = $"{table.Schema}.{table.Name}";

        var checks = new List<SqlBoundCheck>();
        foreach (var constraint in table.Constraints)
        {
            if (constraint.Kind != SqlCatalogConstraintKind.Check)
            {
                continue;
            }

            string subject = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CheckConstraintSubject, constraint.Name, tableName);
            var predicate = SqlPersistedExpression.Load(constraint.CheckExpression!, subject);
            try
            {
                checks.Add(BindCheck(table, constraint, predicate, subject, functions, cancellationToken));
            }
            catch (InsufficientExecutionStackException exception)
            {
                // The walkers check the stack (#1151); a thread too small for the definition is
                // not a damaged catalog. The signal stays an exhausted stack, now naming the
                // definition, so whichever caller asked, the open or a statement, handles it.
                throw SqlPersistedExpression.OutOfStack(subject, exception);
            }
        }

        var defaults = new SqlBoundExpression?[table.Columns.Count];
        var missing = new SqlBoundExpression?[table.Columns.Count];
        List<SqlBoundGeneration>? generated = null;
        List<SqlBoundDomain>? domains = null;
        for (int ordinal = 0; ordinal < defaults.Length; ordinal++)
        {
            var column = table.Columns[ordinal];
            // A format-49 column can have just the domain name. Recover the
            // base modifier before binding defaults and historical values.
            if (SqlSpatialModifier.IsSpatial(column.Type.Type) && column.Spatial is null &&
                column.DomainName is { } name && functions.Types.TryGetDomain(name, out var domain) &&
                domain.Storage.Type == column.Type.Type)
            {
                column.BindSpatial(domain.Spatial);
            }
            if (column.Generation is not null)
            {
                (generated ??= []).Add(SqlPlanExecutor.BindGeneration(table, ordinal, _catalog.DefaultCollation,
                    functions, cancellationToken, out _));
            }
            if (column.DefaultLiteral is not null)
            {
                // Converted to the column's type once, here: no decoded row and no INSERT converts it again.
                defaults[ordinal] = declaredDefaults?[ordinal] ?? SqlPlanExecutor.BindDefaultExpression(column,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnDefaultSubject, column.Name, tableName), functions, _catalog.DefaultCollation, cancellationToken);
            }

            if (column.MissingValueLiteral is { } text)
            {
                // A historical missing value can outlive every visible row that used it.
                // Numeric/binary values decode independently of today's assignment
                // bounds; DDL checks visible rows and DML checks new assignments.
                // Character assignment retains its established trimming/padding.
                var storageType = column.Type.ElementType is not null ? column.Type : new DatabaseTypeInfo(column.Type.Type,
                    column.Type.Type is DatabaseType.String or DatabaseType.Character ? column.Type.MaxLength : null, scale: column.Type.Scale);
                var frozen = new SqlCatalogColumn(column.Name, storageType, true, text, column.Collation) { Enum = column.Enum, Spatial = column.Spatial };
                if (!SqlPersistedExpression.IsDefaultLiteral(SqlPersistedExpression.Load(text, "Missing value")))
                {
                    throw new SqlExecutionException(SqlExecutionException.DamagedDefinitionCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MissingValueNotLiteral, column.Name));
                }
                // A successfully converted identical literal already has its frozen
                // storage value. Preserve the shared immutable constant in that case.
                missing[ordinal] = string.Equals(text, column.DefaultLiteral, StringComparison.Ordinal) && defaults[ordinal] is SqlBoundConstant constant
                    ? constant : SqlPlanExecutor.BindDefaultExpression(frozen,
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnMissingValueSubject, column.Name, tableName), functions, _catalog.DefaultCollation, cancellationToken);
            }
            if (column.DomainName is not null)
            {
                (domains ??= []).Add(BindDomain(table, ordinal, tableName, functions, cancellationToken));
            }
        }

        return new SqlBoundTable(table, checks.ToArray(), defaults, _catalog.DefaultCollation, domains?.ToArray(), missing, generated?.ToArray());
    }

    /// <summary>
    /// Binds a stored column's domain against the engine's type catalog (phase E3): its check as a call
    /// over the column's value, or, when the engine registers no domain of the name, or one over another
    /// storage type or another length, precision or scale than the column stores, an unresolved
    /// binding that fails each write to the column with <c>CS02010</c> while the table opens and its
    /// reads proceed, as owner decision 65 has it for a function. A column keeps the bound it was
    /// created with, so a domain whose base type changed would otherwise bound the column's writes and
    /// a <c>CAST</c> to the domain differently.
    /// </summary>
    private SqlBoundDomain BindDomain(SqlCatalogTable table, int ordinal, string tableName, SqlFunctionEnvironment functions, CancellationToken cancellationToken)
    {
        var column = table.Columns[ordinal];
        string name = column.DomainName!;
        string? reason = !functions.Types.TryGetDomain(name, out var domain)
            ? ErrorMessages.RegistrationMissingReason
            : domain.Storage.Type != column.Type.Type
                || domain.Storage.MaxLength != column.Type.MaxLength
                || domain.Storage.Precision != column.Type.Precision
                || domain.Storage.Scale != column.Type.Scale
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.RegisteredDomainStorageMismatch, domain.BaseType!.Name, SqlType.ForStorage(column.Type).Name)
                : null;
        if (reason is not null)
        {
            // Compiled native domains carry no executable CHECK. Their applied
            // declaration and persisted column facets retain the old write contract
            // while a joint migration is unpublished (and after a failed attempt).
            // External/SQL-defined domains still require their real registration.
            var declared = table.Owner == DatabaseObjectOwner.Schema && _appliedDeclaration is { } applied &&
                string.Equals(table.OwningSchema, applied.Name, StringComparison.OrdinalIgnoreCase)
                ? applied.Types.FirstOrDefault(type => type.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) : null;
            if (declared is not null && domain?.Check is null && declared.StorageType == column.Type.Type &&
                declared.Precision == column.Type.Precision && declared.Scale == column.Type.Scale && column.Type.MaxLength is null)
            { return new SqlBoundDomain(ordinal, name, null, null); }
            return new SqlBoundDomain(ordinal, name, null, new SqlUnresolvedDomain(tableName, column.Name, name, reason));
        }

        if (domain.Check is not { } check)
        {
            return new SqlBoundDomain(ordinal, domain.Name, null, null);
        }

        var call = new SqlBoundCall(check, [new SqlBoundColumn(ordinal)], SqlFunctionResolver.CoercionTargets(check, 1),
            new SqlBoundCollation(column.Collation ?? _catalog.DefaultCollation), functions.Database, cancellationToken);
        return new SqlBoundDomain(ordinal, domain.Name, call, null);
    }

    /// <summary>
    /// Finds the first stored column of the database, in catalog order, whose domain the engine does
    /// not resolve: what an engine build verifies for a database it declares (provisioning step 6,
    /// phase E3), binding every table version it has not bound yet.
    /// </summary>
    /// <returns>The first unresolved domain, or null when every column's domain resolves.</returns>
    /// <exception cref="DatabaseException">A persisted definition of a table does not load.</exception>
    internal SqlUnresolvedDomain? FindUnresolvedDomain(CancellationToken cancellationToken = default)
        => GetValidation(cancellationToken).Domain;

    /// <summary>
    /// Binds one persisted CHECK: its tree when every call resolves, or an unresolved binding that
    /// fails each write with <c>CS01009</c> (owner decision 65) when a call names a function the
    /// engine's catalog does not resolve, or an application function whose registered result no
    /// longer fits where the predicate uses it (a BOOLEAN predicate, a comparison, an arithmetic
    /// operand). Anything else that does not bind is a damaged catalog.
    /// </summary>
    /// <exception cref="DatabaseException">The predicate does not bind and no call explains it.</exception>
    /// <exception cref="InsufficientExecutionStackException">The thread has too little stack left to walk the predicate.</exception>
    private SqlBoundCheck BindCheck(SqlCatalogTable table, SqlCatalogConstraint constraint, SqlExpression predicate, string subject, SqlFunctionEnvironment functions, CancellationToken cancellationToken)
    {
        DatabaseException failure;
        try
        {
            // Binding, not the DDL's acceptance rules: see SqlPersistedExpression.Bind. The bound
            // tree is what every write to this version evaluates, so a write resolves no column,
            // function or collation of the predicate again.
            var bound = SqlPlanExecutor.BindPersistedCheck(predicate, table, _catalog.DefaultCollation, functions, constraint.CheckFunctionCalls, cancellationToken);
            return new SqlBoundCheck(constraint, predicate, ColumnOrdinals(table, predicate), bound);
        }
        catch (DatabaseException exception)
        {
            failure = exception;
        }

        // A call the engine's catalog does not resolve is an application change, not damage: the
        // predicate binds as unresolved, the table opens and its reads proceed, and each write that
        // would evaluate the predicate fails with CS01009. Looked for only once binding failed, so
        // a predicate that binds costs nothing more.
        var unresolved = FindUnresolvedCall(table, predicate, subject, constraint.CheckFunctionCalls, functions);
        if (unresolved is null && failure is SqlFunctionResultMismatchException mismatch)
        {
            // An application function the engine registers, with a result that no longer fits where
            // the stored predicate uses it: its registration changed after the predicate was stored.
            unresolved = new SqlUnresolvedDefinition(subject, Signature(table, mismatch.Call, functions),
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.RegisteredResultTypeMismatch, mismatch.Returned, mismatch.Needed));
        }

        if (unresolved is not null)
        {
            return new SqlBoundCheck(constraint, predicate, ColumnOrdinals(table, predicate),
                new SqlBoundFailure(() => throw SqlEvaluationException.UnregisteredFunction(unresolved)), unresolved);
        }

        if (failure is SqlEvaluationException { Code: SqlEvaluationException.FunctionSignatureMismatchCode })
        {
            // Not damage: DDL before #1189 did not match calls against their signatures, so a
            // format-4 catalog can hold such a predicate, which never had a value. Format 4 is
            // unreleased and carries no such definition forward (#1152); the open fails, coded.
            throw new DatabaseException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlBoundTableCacheBindCheckDatabase, subject, constraint.CheckExpression, failure.Message, SqlPersistedExpression.UncheckedCallHint),
                SqlExecutionException.DiagnosticsOf(failure, SqlExecutionException.DamagedDefinitionCode, discardLocations: true), failure);
        }

        throw new DatabaseException(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlBoundTableCacheBindCheckDatabase2, subject, constraint.CheckExpression, failure.Message, SqlPersistedExpression.DamagedCatalogHint),
            SqlExecutionException.DiagnosticsOf(failure, SqlExecutionException.DamagedDefinitionCode, discardLocations: true), failure);
    }

    /// <summary>
    /// Finds the first call of a persisted predicate, its arguments before itself, that names a
    /// function the engine's catalog does not resolve: a name it does not register, a name it
    /// registers as an aggregate, or a registered name none of whose overloads, or more than one,
    /// accepts the call. An unavailable recorded signature stays unresolved even when
    /// another overload under the same name would accept the arguments.
    /// </summary>
    /// <returns>The unresolved call, or null when every call resolves.</returns>
    /// <exception cref="InsufficientExecutionStackException">The thread has too little stack left to walk the predicate.</exception>
    private SqlUnresolvedDefinition? FindUnresolvedCall(SqlCatalogTable table, SqlExpression predicate, string subject, IReadOnlyList<string> identities, SqlFunctionEnvironment functions)
    {
        var scope = new SqlExpressionEvaluator(table.Columns, null, defaultCollation: _catalog.DefaultCollation, functions: functions);
        SqlDefinitionBinder.PinCalls(predicate, scope, identities);
        return Find(predicate);

        SqlUnresolvedDefinition? Find(SqlExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            foreach (var child in SqlPlanner.Children(expression))
            {
                if (Find(child) is { } found)
                {
                    return found;
                }
            }

            if (expression is not SqlFunctionCallExpression call || SqlStandardLibrary.IsEvaluatorForm(call.FunctionName) ||
                Unresolved(call) is not { } reason)
            {
                return null;
            }

            return new SqlUnresolvedDefinition(subject, Signature(scope, call), reason);
        }

        string? Unresolved(SqlFunctionCallExpression call)
        {
            if (!functions.Catalog.TryGetOverloads(call.FunctionName, out var overloads))
            {
                return ErrorMessages.RegistrationMissingReason;
            }
            if (overloads[0].Kind != SqlFunctionKind.Scalar)
            {
                return ErrorMessages.RegisteredAsAggregateReason;
            }

            try
            {
                var resolved = scope.ResolveFunction(call);
                if (resolved is null)
                {
                    // Resolve only to explain the missing identity; never use the replacement.
                    var diagnostic = new SqlExpressionEvaluator(table.Columns, null, defaultCollation: _catalog.DefaultCollation, functions: functions);
                    _ = diagnostic.ResolveFunction(call);
                    return string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.RecordedFunctionIdentityMissing, SqlDefinitionBinder.DescribeIdentity(scope.RecordedIdentity(call)!));
                }
                return resolved.Volatility != SqlFunctionVolatility.Immutable
                    ? ErrorMessages.ImmutableRegistrationMissing
                    : resolved is SqlExpressionFunction { Unresolved: { } reason } ? reason : null;
            }
            catch (SqlEvaluationException exception) when (exception.Code == SqlEvaluationException.AmbiguousFunctionCallCode)
            {
                return string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.OverloadSelectionAmbiguousReason, exception.Message);
            }
            catch (SqlEvaluationException exception) when (exception.Code == SqlEvaluationException.FunctionSignatureMismatchCode)
            {
                return string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.NoAcceptedOverloadReason, exception.Message);
            }
        }
    }

    /// <summary>A call as a persisted definition makes it, its arguments typed over the table: <c>slugify(TEXT)</c>.</summary>
    private string Signature(SqlCatalogTable table, SqlFunctionCallExpression call, SqlFunctionEnvironment functions)
        => Signature(new SqlExpressionEvaluator(table.Columns, null, defaultCollation: _catalog.DefaultCollation, functions: functions), call);

    private static string Signature(SqlExpressionEvaluator scope, SqlFunctionCallExpression call)
    {
        var signature = new StringBuilder(call.FunctionName).Append('(');
        for (int index = 0; index < call.Arguments.Count; index++)
        {
            signature.Append(index == 0 ? string.Empty : ", ").Append(call.Arguments[index] is SqlStarExpression
                ? "*"
                : SqlType.NameOf(scope.StaticTypeOf(call.Arguments[index])));
        }

        return signature.Append(')').ToString();
    }

    /// <summary>
    /// Finds the first persisted definition of the database, in catalog order, that calls a function
    /// the engine does not resolve: what an engine build verifies for a database it declares
    /// (provisioning step 6, owner decision 65), binding every table version it has not bound yet.
    /// </summary>
    /// <returns>The first unresolved definition, or null when every definition binds.</returns>
    /// <exception cref="DatabaseException">A persisted definition of a table does not load.</exception>
    internal SqlUnresolvedDefinition? FindUnresolved(CancellationToken cancellationToken = default)
        => GetValidation(cancellationToken).Definition;

    internal static int[] ColumnOrdinals(SqlCatalogTable table, SqlExpression predicate)
    {
        var ordinals = new List<int>();
        Collect(predicate);
        return ordinals.ToArray();

        void Collect(SqlExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlColumnReferenceExpression column)
            {
                for (int ordinal = 0; ordinal < table.Columns.Count; ordinal++)
                {
                    if (string.Equals(table.Columns[ordinal].Name, column.ColumnName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ordinals.Contains(ordinal))
                        {
                            ordinals.Add(ordinal);
                        }

                        break;
                    }
                }
            }

            foreach (var child in SqlPlanner.Children(expression))
            {
                Collect(child);
            }
        }
    }

    private sealed record Validation(SqlUnresolvedDefinition? Definition, SqlUnresolvedDomain? Domain,
        IReadOnlyDictionary<SqlCatalogTable, SqlBoundFailure>? IndexPredicates);

    private sealed record JsonWriteUsage(ulong Generation, bool Used);

    private static SqlValueSpillMode GetValueSpillMode(SqlFunctionEnvironment functions)
    {
        // SQL compares values. Opaque application code can additionally observe CLR
        // reference identity, including through a later consumer of a window CTE.
        // A value-only temp codec cannot promise that identity. Keep the base owner
        // for such catalogs, rather than changing the callback's result on decoding.
        if (functions.Types.HasApplicationCasts || functions.Types.HasDomainChecks) { return SqlValueSpillMode.None; }
        var mode = SqlValueSpillMode.ValueRunsAndIndexedPartitions;
        if (!functions.Catalog.HasApplicationFunctions) { return mode; }
        foreach (var function in functions.Catalog)
        {
            if (SqlStandardLibrary.Contains(function)) { continue; }
            // A numeric SQL function keeps the existing partition-at-a-time window
            // path. Any SQL-defined body excludes the indexed partition fallback.
            if (function is SqlExpressionFunction) { mode = SqlValueSpillMode.ValueRuns; }
            foreach (var parameter in function.Parameters)
            { if (ReferenceParameter(parameter)) { return SqlValueSpillMode.None; } }
            if (function.VariadicParameter is { } variadic && ReferenceParameter(variadic)) { return SqlValueSpillMode.None; }
        }
        return mode;

        static bool ReferenceParameter(SqlType parameter) => parameter.IsPseudo || parameter.Storage.Type is
            DatabaseType.String or DatabaseType.Character or DatabaseType.Binary or DatabaseType.Json or DatabaseType.JsonBinary;
    }

    // A refresh replaces the whole state. A slow binding retains its original environment and
    // table map and cannot publish an old result into the replacement generation.
    [global::System.Diagnostics.DebuggerDisplay("CacheState")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundTableCache.CacheState.DebugView))]
    private sealed class CacheState
    {
        private readonly SqlBoundTableCache _owner;
        internal readonly ConditionalWeakTable<SqlCatalogTable, SqlBindingEntry<SqlBoundTable>> Bound = new();
        internal readonly ConditionalWeakTable<SqlCatalogTable, ConditionalWeakTable<SqlCatalogIndex, SqlBindingEntry<SqlBoundExpression>>> IndexPredicates = new();
        internal bool IsCurrent => ReferenceEquals(Volatile.Read(ref _owner._state), this);
        internal void RecordValidationWalk() => Interlocked.Increment(ref _owner._validationWalkCount);
        internal readonly SqlBoundTableCache? StatementBindings;
        internal readonly bool HasQueryFunctions;
        internal readonly SqlFunctionEnvironment Functions;
        internal readonly SqlValueSpillMode ValueSpillMode;
        internal ulong ValidatedGeneration;
        internal SqlBindingEntry<Validation>? Validation;
        internal bool HasUnresolvedIndexPredicates;
        internal JsonWriteUsage? JsonWrites;

        internal CacheState(SqlBoundTableCache owner, SqlFunctionEnvironment functions)
        {
            _owner = owner;
            Functions = functions;
            ValueSpillMode = GetValueSpillMode(functions);
            if (functions.Types.HasEnums || functions.Catalog.HasApplicationFunctions && functions.Catalog.OfType<SqlExpressionFunction>().Any())
            {
                HasQueryFunctions = functions.Catalog.OfType<SqlExpressionFunction>().Any(function => function.Query is not null);
                StatementBindings = new SqlBoundTableCache(owner, this);
            }
            // A new environment has no validated predicate bindings yet. Keep the DML
            // guard armed until validation proves this generation has no unresolved index.
            HasUnresolvedIndexPredicates = owner._catalog.Tables.Any(table =>
                owner._catalog.GetIndexes(table.ObjectId).Any(static index => index.Predicate is not null));
        }

        internal SqlBoundTable Get(SqlCatalogTable table, CancellationToken cancellationToken)
        {
            if (!Bound.TryGetValue(table, out var entry)) { entry = Bound.GetValue(table, CreateEntry); }
            return entry.Get(cancellationToken);
        }

        private SqlBindingEntry<SqlBoundTable> CreateEntry(SqlCatalogTable table)
            => new(token => _owner.Bind(table, Functions, token));

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundTableCache.CacheState value)
            {
                _ = value;
            }
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundTableCache value)
        {
            _ = value;
        }
    }
}
