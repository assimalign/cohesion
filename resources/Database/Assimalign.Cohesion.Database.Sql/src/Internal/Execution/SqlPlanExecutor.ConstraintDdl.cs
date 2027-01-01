using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    internal static Action? ReferencedTablesLocked { get; set; }
    private async Task CreateConstrainedTableAsync(SqlCreateTablePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // Every DEFAULT must convert to its column before anything is reserved, as ADD COLUMN
        // requires: a default the column cannot store would otherwise be published and fail
        // every later INSERT that omits the column.
        var defaults = new SqlBoundExpression?[plan.Columns.Count];
        for (int ordinal = 0; ordinal < plan.Columns.Count; ordinal++)
        {
            var column = plan.Columns[ordinal];
            if (column.DefaultLiteral is not null)
            {
                defaults[ordinal] = BindDefaultExpression(column, $"DEFAULT of column '{column.Name}' on table '{plan.Schema}.{plan.Name}'", _definitions.Functions, _catalog.DefaultCollation, cancellationToken, declaring: true);
            }
        }

        var provisional = new SqlCatalogTable(0, plan.Schema, plan.Name, plan.Columns, plan.PrimaryKey);
        var parents = new SortedDictionary<ulong, SqlCatalogTable>();
        var constraints = BindConstraints(provisional, plan.Constraints, parents);
        await LockReferencedTablesAsync(parents, statement, cancellationToken).ConfigureAwait(false);
        // Rebind after waiting: a parent definition might have changed while acquiring its lock.
        constraints = BindConstraints(provisional, plan.Constraints);
        // An unpublished counter alone can share the next catalog wait. The identity
        // becomes durable before any physical work under the first tree owner's intent.
        bool ifNotExists = plan.IfNotExists && statement.ProvisioningSchema is null;
        var table = await _catalog.ReserveStatementTableAsync(plan.Schema, plan.Name, plan.Columns, plan.PrimaryKey,
            constraints, statement.ProvisioningSchema, ifNotExists, cancellationToken, statement.ScriptReceipt).ConfigureAwait(false);
        if (table is null) { return; }
        SqlCatalogScriptPublication? publication = null;
        if (statement.ScriptReceipt is { } expected)
        {
            // Reservation advances exactly one generation and preserves the completed prefix.
            // Derive that expected state instead of accepting a fresh snapshot that could include
            // an intervening publication.
            var previous = expected.Previous!;
            ulong reservedGeneration = checked(expected.ExpectedGeneration + 1);
            var reserved = new SqlCatalogScript(previous.Name, previous.ContentHash, previous.StatementCount,
                previous.CompletedStatements, previous.BaseGeneration, reservedGeneration,
                previous.Objects, previous.StatementObjects, previous.StatementParameterTypes);
            publication = new SqlCatalogScriptPublication(expected.Name, expected.ContentHash, expected.StatementCount,
                reserved, reservedGeneration, expected.ExpectedObject);
        }

        bool published = false;
        try
        {
            // Lock before publication and retain the statement's DDL owner through transaction
            // end. PostgreSQL tablecmds.c:1112-1118,1390-1394 likewise retains
            // AccessExclusiveLock on the newly created relation through transaction end.
            await statement.Coordinator.LockManager.AcquireAsync(statement.DdlLockOwner,
                LockResource.Object(table.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);

            // Bind the persisted definitions of the version about to be published, from their
            // stored text, so no write to the new table ever parses them.
            _definitions.GetDeclared(table, defaults, cancellationToken);
            published = await PublishConstrainedTableAsync(table, plan.Constraints, statement, cancellationToken,
                replaceExisting: false, publication, ifNotExists).ConfigureAwait(false);
        }
        finally
        {
            // A competing table can win the name after reservation. The consumed
            // identity needs the same confirmation as when the build fails.
            if (!published && statement.ScriptReceipt is null)
            {
                try { _catalog.ConfirmReservation(); }
                catch (StorageOfflineException offline)
                {
                    throw DatabaseTransactionCommitUnconfirmedException.Create(SqlDatabase.OfflineCode, statement.DatabaseName, offline);
                }
            }
        }
    }

    private async Task LockReferencedTablesAsync(SortedDictionary<ulong, SqlCatalogTable> parents, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        foreach (ulong parent in parents.Keys)
        {
            await statement.Coordinator.LockManager.AcquireAsync(statement.DdlLockOwner, LockResource.Object(parent),
                LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
        }
        ReferencedTablesLocked?.Invoke();
        // Object locks protect identities, not names. Rebinding a replacement after
        // waiting on its retired owner's lock would read uncommitted parent rows.
        foreach (var parent in parents.Values)
        {
            if (!_catalog.TryGetTable(parent.Schema, parent.Name, out var current))
            {
                throw new SqlDefinitionChangedException(parent);
            }
            EnsureSameIdentity(parent, current);
        }
    }

    // The publication commit covers the preceding tree builds and backfills.
    // Until then the owner intents cover every unpublished tree page.
    private async Task<bool> PublishConstrainedTableAsync(SqlCatalogTable table, IReadOnlyList<SqlConstraintDefinition> definitions,
        SqlStatementContext statement, CancellationToken cancellationToken, bool replaceExisting,
        SqlCatalogScriptPublication? publication = null, bool ifNotExists = false)
    {
        publication ??= statement.ScriptReceipt;
        var indexes = new List<SqlCatalogIndex>();
        bool primaryCreated = false;
        for (int i = 0; i < definitions.Count; i++)
        {
            var definition = definitions[i];
            if (definition.Kind is not (SqlConstraintKind.Unique or SqlConstraintKind.PrimaryKey))
            {
                continue;
            }

            if (definition.Kind == SqlConstraintKind.PrimaryKey && primaryCreated)
            {
                continue;
            }

            if (definition.Kind == SqlConstraintKind.PrimaryKey)
            {
                primaryCreated = true;
            }

            var columns = definition.Kind == SqlConstraintKind.PrimaryKey ? table.PrimaryKeyColumns : definition.Columns;
            indexes.Add(new SqlCatalogIndex(table.ObjectId, ConstraintName(table, definition, i), columns, true, table.Owner, table.OwningSchema, isPrimaryKey: definition.Kind == SqlConstraintKind.PrimaryKey)
                { IsClustered = definition.IsClustered == true });
        }
        if (!replaceExisting && !primaryCreated && table.PrimaryKeyColumns.Count > 0)
        {
            indexes.Add(new SqlCatalogIndex(table.ObjectId, $"PrimaryKey_{table.Name}", table.PrimaryKeyColumns, true, table.Owner, table.OwningSchema, isPrimaryKey: true));
        }

        SqlCatalogIndex? main = table.ClusteredIndex;
        foreach (var index in indexes)
        {
            if (!index.IsClustered) { continue; }
            RequireFirst(table, main);
            main = index;
        }
        if (replaceExisting && main is not null && table.ClusteredIndex is null)
        {
            await ChangeClusteringAsync(ReadCurrentTable(table), table, indexes, null, "ALTER TABLE ADD CLUSTERED",
                statement, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (replaceExisting && publication is not null && indexes.Count != 0)
        {
            SqlCatalog.CheckScriptReceipt(publication, SqlObjectIdentity.Table(table.Schema, table.Name), generationAdvance: 1);
        }
        var created = new List<string>();
        int commitsBeforePublication = statement.Metrics.SelfCommits;
        try
        {
            if (indexes.Count > 0)
            {
                foreach (var metadata in indexes)
                {
                    await BuildIndexAsync(table, new IndexDefinition(metadata.Name, IndexKind.BTree, true),
                        metadata.ColumnNames.Select(column => FindColumnOrdinal(table, column)).ToArray(), statement,
                        () => created.Add(metadata.Name), cancellationToken, empty: !replaceExisting).ConfigureAwait(false);
                }
            }
            if (!await _catalog.PublishTableAsync(table, indexes, PublishedRegistrations(indexes),
                replaceExisting, cancellationToken, publication, ifNotExists).ConfigureAwait(false))
            {
                return false;
            }
            statement.Metrics.RecordSelfCommit();
            AfterSelfCommit?.Invoke();
            return true;
        }
        finally
        {
            if (statement.Metrics.SelfCommits == commitsBeforePublication)
            {
                foreach (string index in created)
                {
                    await _indexManager.DropIndexAsync(statement.Transaction, table.ObjectId, index, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<DatabaseResult> ExecuteAddConstraintAsync(SqlAddConstraintPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // The backfill below validates every existing row against latest state, so
        // it needs table-grain exclusivity, not the row-grain referential locks
        // DML uses: the Exclusive lock on this table taken here, plus the
        // Exclusive locks on every referenced parent taken by
        // LockReferencedTablesAsync once the constraint has been bound.
        await AcquireObjectLockAsync(statement, plan.Table.Schema, plan.Table.Name, "ALTER TABLE ADD CONSTRAINT", cancellationToken).ConfigureAwait(false);
        EnsureCurrentDefinition(plan.Table);
        if (plan.Constraint.Kind == SqlConstraintKind.PrimaryKey && plan.Table.PrimaryKeyColumns.Count > 0)
        {
            throw SqlConstraintDeclaration.MultiplePrimaryKeys(plan.Table.Name, ConstraintName(plan.Table, plan.Constraint, 0));
        }

        if (plan.Constraint.IsClustered == true)
        { CheckClustering(plan.Table, "ALTER TABLE ADD CLUSTERED", statement); }
        var parents = new SortedDictionary<ulong, SqlCatalogTable>();
        var constraints = BindConstraints(plan.Table, [plan.Constraint], parents);
        await LockReferencedTablesAsync(parents, statement, cancellationToken).ConfigureAwait(false);
        constraints = BindConstraints(plan.Table, [plan.Constraint]);
        var primary = plan.Constraint.Kind == SqlConstraintKind.PrimaryKey ? plan.Constraint.Columns : plan.Table.PrimaryKeyColumns;
        var columns = plan.Table.Columns.Select(column => primary.Contains(column.Name, StringComparer.OrdinalIgnoreCase)
            ? new SqlCatalogColumn(column.Name, column.Type, false, column.DefaultLiteral, column.Collation, column.DomainName, column.DefaultFunctionCalls, column.Identity, column.MissingValueLiteral) { RecastDefault = column.RecastDefault, Generation = column.Generation, Enum = column.Enum, Spatial = column.Spatial } : column).ToArray();
        var replacement = new SqlCatalogTable(plan.Table.ObjectId, plan.Table.Schema, plan.Table.Name, columns,
            primary, plan.Table.Owner, plan.Table.OwningSchema, plan.Table.Constraints.Concat(constraints).ToArray(),
            plan.Table.DroppedColumnOrdinals) { ClusteredIndex = plan.Table.ClusteredIndex, RowNumberIndex = plan.Table.RowNumberIndex };
        var snapshot = ConstraintCurrentSnapshot(statement);
        var progress = plan.Constraint.IsClustered == true ? null : statement.ProvisioningProgress;
        long total = progress is null ? 0 : Scan(new(plan.Table), statement, cancellationToken, snapshot).LongCount();
        _definitions.Get(replacement, cancellationToken).RequireBoundChecks();
        long processed = 0;
        progress?.Invoke(0, total);
        foreach (var (_, row) in Scan(new(plan.Table), statement, cancellationToken, snapshot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < columns.Length; i++)
            {
                // A value stored outside the row is not null and was converted to this type when it was written.
                if (!columns[i].IsVirtual && row[i] is not SqlLargeValue) { CoerceForColumn(row[i], columns[i]); }
            }
            ValidateRows(replacement, [row], statement, cancellationToken, current: true);
            progress?.Invoke(++processed, total);
        }

        // The backfill binds the replacement version, which is the instance published below.
        await PublishConstrainedTableAsync(replacement, [plan.Constraint], statement, cancellationToken, replaceExisting: true).ConfigureAwait(false);
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    private async Task<DatabaseResult> ExecuteAddColumnAsync(SqlAddColumnPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        await AcquireObjectLockAsync(statement, plan.Schema, plan.Name, "ALTER TABLE ADD COLUMN", cancellationToken).ConfigureAwait(false);
        _catalog.TryGetTable(plan.Schema, plan.Name, out var table);
        if (table.FindColumn(plan.Column.Name) is not null)
        {
            throw new SqlExecutionException(SqlExecutionException.DuplicateColumnCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutionColumnExists, plan.Column.Name));
        }

        // Validate even on an empty table: publishing an unusable default would
        // defer the failure until a later INSERT. No catalog or row writes occur
        // until every default and existing-row constraint has been checked.
        var column = plan.Column;
        SqlBoundExpression? boundDefault = null;
        if (column.DefaultLiteral is not null)
        {
            var expression = SqlPersistedExpression.Load(column.DefaultLiteral, "ADD COLUMN DEFAULT");
            var scope = new SqlExpressionEvaluator([], null, defaultCollation: _catalog.DefaultCollation,
                functions: _definitions.Functions, cancellationToken: cancellationToken);
            bool sequenceDefault = SqlSequenceDefault.IsCandidate(expression);
            if (!sequenceDefault)
            { SqlDefinitionBinder.PinCalls(expression, scope, column.DefaultFunctionCalls); SqlPersistedExpression.Bind(expression, scope, declaring: true); }
            var volatility = sequenceDefault ? SqlFunctionVolatility.Volatile : DefaultVolatility(expression, scope);
            if (volatility == SqlFunctionVolatility.Volatile &&
                Scan(new(table), statement, cancellationToken, ConstraintCurrentSnapshot(statement)).Any())
            {
                throw new SqlPlanningException("CS03027", string.Format(CultureInfo.CurrentCulture, ErrorMessages.VolatileDefaultBackfill, column.Name));
            }
            boundDefault = BindDefaultExpression(column, $"DEFAULT of column '{column.Name}' on table '{plan.Schema}.{plan.Name}'",
                _definitions.Functions, _catalog.DefaultCollation, cancellationToken, declaring: true);
            string? missing = volatility == SqlFunctionVolatility.Volatile ? null
                : SqlPersistedExpression.IsDefaultLiteral(expression) ? column.DefaultLiteral
                : FrozenDefaultLiteral(DeclaredDefaultValue(boundDefault, column, cancellationToken, statement.TransactionStart), column.Type.Type);
            column = new SqlCatalogColumn(column.Name, column.Type, column.IsNullable, column.DefaultLiteral, column.Collation,
                column.DomainName, column.DefaultFunctionCalls, column.Identity, missing) { Enum = column.Enum, Spatial = column.Spatial };
        }

        var columns = table.Columns.Append(column).ToArray();
        int primaryOrdinal = -1;
        for (int ordinal = 0; ordinal < plan.Constraints.Count; ordinal++)
        {
            if (plan.Constraints[ordinal].Kind == SqlConstraintKind.PrimaryKey)
            {
                primaryOrdinal = ordinal;
                break;
            }
        }
        var primaryDefinition = primaryOrdinal < 0 ? null : plan.Constraints[primaryOrdinal];
        if (primaryDefinition is not null && table.PrimaryKeyColumns.Count > 0)
        {
            throw SqlConstraintDeclaration.MultiplePrimaryKeys(table.Name, ConstraintName(table, primaryDefinition, primaryOrdinal));
        }

        if (plan.Constraints.Any(item => item.IsClustered == true))
        { CheckClustering(table, "ALTER TABLE ADD COLUMN CLUSTERED", statement); }
        var primary = primaryDefinition?.Columns ?? table.PrimaryKeyColumns;
        // The added column takes the next physical ordinal: the replacement keeps the
        // table's dropped ordinals, so every existing column keeps its own (the catalog
        // refuses a replacement that does not).
        var provisional = new SqlCatalogTable(table.ObjectId, table.Schema, table.Name, columns, primary, table.Owner, table.OwningSchema,
            table.Constraints, table.DroppedColumnOrdinals) { ClusteredIndex = table.ClusteredIndex, RowNumberIndex = table.RowNumberIndex };
        var parents = new SortedDictionary<ulong, SqlCatalogTable>();
        var constraints = BindConstraints(provisional, plan.Constraints, parents);
        await LockReferencedTablesAsync(parents, statement, cancellationToken).ConfigureAwait(false);
        constraints = BindConstraints(provisional, plan.Constraints);
        var replacement = new SqlCatalogTable(table.ObjectId, table.Schema, table.Name, columns, primary, table.Owner, table.OwningSchema,
            table.Constraints.Concat(constraints).ToArray(), table.DroppedColumnOrdinals)
        {
            ClusteredIndex = table.ClusteredIndex,
            RowNumberIndex = table.RowNumberIndex,
        };
        var declared = _definitions.GetDeclared(replacement, [.. _definitions.Get(table, cancellationToken).DefaultValues, boundDefault], cancellationToken);
        declared.RequireBoundChecks();
        if ((column.Generation is null || column.IsVirtual) && plan.Column.IsNullable && plan.Constraints.Count == 0)
        {
            // Existing columns and constraints are unchanged. A nullable field's missing
            // value is one immutable literal, so validate it once instead of scanning rows.
            var definition = _definitions.Get(replacement, cancellationToken);
            var row = new object?[columns.Length];
            row[^1] = definition.MissingValues[^1] is { } literal ? DefaultValue(literal, cancellationToken) : null;
            try
            {
                // This synthetic row has only the new column. No existing generation
                // or domain is assigned when freezing the missing value.
                if (definition.DomainAt(columns.Length - 1) is { } domain)
                {
                    CheckDomain(replacement, domain, row, ExecutionEvaluator(null, cancellationToken, transactionTimestamp: statement.TransactionStart));
                }
            }
            catch (SqlConstraintViolationException)
            {
                // An empty table assigns no missing value. Keep that DDL legal even
                // when all retained versions are tombstoned. Valid defaults never scan.
                if (Scan(new(table), statement, cancellationToken, ConstraintCurrentSnapshot(statement)).Any())
                {
                    throw;
                }
            }
            _definitions.Adopt(await SelfCommitAsync(statement,
                _catalog.AddColumnAsync(plan.Schema, plan.Name, column, cancellationToken, statement.ScriptReceipt)).ConfigureAwait(false), replacement, CancellationToken.None);
            return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
        }
        if (column.Identity is not null || column.Generation is { IsVirtual: false })
        {
            var generationEvaluator = column.Generation is null ? null : ExecutionEvaluator(null, cancellationToken, transactionTimestamp: statement.TransactionStart);
            var extraIndexes = plan.Constraints.Select((definition, index) => (definition, index))
                .Where(item => item.definition.Kind is SqlConstraintKind.Unique or SqlConstraintKind.PrimaryKey)
                .Select(item => new SqlCatalogIndex(table.ObjectId, ConstraintName(replacement, item.definition, item.index),
                    item.definition.Columns, true, table.Owner, table.OwningSchema, item.definition.Kind == SqlConstraintKind.PrimaryKey)
                    { IsClustered = item.definition.IsClustered == true }).ToArray();
            SqlCatalogTable? prepared = null;
            await RewriteTableAsync(table, statement, cancellationToken,
                (_, id) => prepared = new SqlCatalogTable(id, replacement.Schema, replacement.Name, columns,
                    replacement.PrimaryKeyColumns, replacement.Owner, replacement.OwningSchema, replacement.Constraints),
                values =>
                {
                    var converted = new object?[columns.Length];
                    values.CopyTo(converted, 0);
                    if (generationEvaluator is not null)
                    {
                        ComputeGenerated(declared, converted, generationEvaluator, columns.Length - 1);
                        if (declared.DomainAt(columns.Length - 1) is { } domain)
                        {
                            CheckDomain(replacement, domain, converted, generationEvaluator);
                        }
                    }
                    else
                    {
                        converted[^1] = CoerceForColumn(SqlSequenceExecution.Current!.AllocatePreparedIdentity(_catalog.IdentitySequence(prepared!.ObjectId, column.Name)), column);
                    }
                    ValidateRows(replacement, [converted], statement, cancellationToken, checksOnly: true);
                    return converted;
                }, (built, indexes) => ValidateRewriteReferences(built, indexes, parents.Values, column.Name, statement, cancellationToken),
                definitionChange: true, additionalIndexes: extraIndexes).ConfigureAwait(false);
            return new SqlQueryResult(DatabaseResultStatus.Success, 0);
        }
        // Backfill is logical: missing trailing fields resolve from the immutable
        // replacement metadata. Existing row bytes and MVCC stamps never change;
        // one durable catalog publication makes the complete addition visible.
        var snapshot = ConstraintCurrentSnapshot(statement);
        var progress = plan.Constraints.Any(item => item.IsClustered == true) ? null : statement.ProvisioningProgress;
        long total = progress is null ? 0 : Scan(new(replacement), statement, cancellationToken, snapshot).LongCount();
        var bound = plan.Column.DomainName is null ? null : _definitions.Get(replacement, cancellationToken);
        var virtualCheck = column.IsVirtual && !column.IsNullable ? declared.GenerationAt(columns.Length - 1) : null;
        var evaluator = bound is null && virtualCheck is null ? null : ExecutionEvaluator(null, cancellationToken, transactionTimestamp: statement.TransactionStart);

        // Each existing row is assigned the new column's default, or NULL, of its domain (phase E3).
        int[]? added = bound is null ? null : [columns.Length - 1];
        long processed = 0;
        progress?.Invoke(0, total);
        foreach (var (_, row) in Scan(new(replacement), statement, cancellationToken, snapshot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (virtualCheck is not null) { ValidateVirtualNotNull(column, virtualCheck, row, evaluator!); }
            else if (!column.IsVirtual) { row[^1] = CoerceForColumn(row[^1], column); }
            if (added is not null)
            {
                CheckDomains(bound!, row, evaluator!, added);
            }
            ValidateRows(replacement, [row], statement, cancellationToken, current: true);
            progress?.Invoke(++processed, total);
        }

        if (plan.Constraints.Count == 0)
        {
            // The catalog publishes its own copy of the replacement definition, built from the
            // same column and constraint instances, so it adopts the replacement's bindings.
            _definitions.Adopt(await SelfCommitAsync(statement, _catalog.AddColumnAsync(
                plan.Schema, plan.Name, column, cancellationToken, statement.ScriptReceipt)).ConfigureAwait(false),
                replacement, CancellationToken.None);
        }
        else
        {
            await PublishConstrainedTableAsync(replacement, plan.Constraints, statement, cancellationToken, replaceExisting: true).ConfigureAwait(false);
        }
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    private async Task<DatabaseResult> ExecuteDropConstraintAsync(SqlDropConstraintPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        await AcquireObjectLockAsync(statement, plan.Table.Schema, plan.Table.Name, "ALTER TABLE DROP CONSTRAINT", cancellationToken).ConfigureAwait(false);
        EnsureCurrentDefinition(plan.Table);
        if (plan.Table.Constraints.Any(c => string.Equals(c.Name, plan.ConstraintName, StringComparison.OrdinalIgnoreCase)))
        {
            // The new version no longer carries the constraint, so the dropped predicate is
            // never evaluated again; it keeps the other bindings of the version it came from.
            _definitions.Adopt(await SelfCommitAsync(statement, _catalog.DropConstraintAsync(
                plan.Table.Schema, plan.Table.Name, plan.ConstraintName, cancellationToken, statement.ScriptReceipt)).ConfigureAwait(false), plan.Table, CancellationToken.None);
        }
        else if (_catalog.TryGetIndex(plan.Table.ObjectId, plan.ConstraintName, out var index) && index.IsPrimaryKey)
        {
            await ExecuteDropPrimaryKeyAsync(plan.Table, index, statement, cancellationToken).ConfigureAwait(false);
        }
        else if (index is not null && index.IsUnique)
        {
            return await ExecuteDropIndexAsync(new SqlDropIndexPlan(plan.Table, plan.ConstraintName, false), statement, cancellationToken, "DROP CONSTRAINT").ConfigureAwait(false);
        }
        else
        {
            throw new SqlExecutionException(SqlExecutionException.UndefinedObjectCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutionConstraintMissing, plan.ConstraintName, plan.Table.Name));
        }

        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    // DROP CONSTRAINT on a primary key: the key and its index leave in one catalog commit. The
    // columns keep NOT NULL. A foreign key on the key's columns, the table's own included,
    // refuses the drop, as for a unique index (EnsureCanDropIndex). A key has the owner of its
    // table, which the caller checked with the table's lock.
    private async Task ExecuteDropPrimaryKeyAsync(SqlCatalogTable table, SqlCatalogIndex key, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        EnsureNotReferenced(table, key);
        if (key.IsClustered)
        {
            await ChangeClusteringAsync(table, table, null, key, "DROP CONSTRAINT", statement, cancellationToken).ConfigureAwait(false);
            return;
        }
        var updated = await SelfCommitAsync(statement, _catalog.DropPrimaryKeyAsync(
            table.Schema, table.Name, key.Name, cancellationToken, statement.ScriptReceipt)).ConfigureAwait(false);
        await RemoveDroppedIndexesAsync(statement, [key], cancellationToken: CancellationToken.None).ConfigureAwait(false);
        // The key is no part of a bound definition, so the new version keeps the bindings of
        // the version it came from.
        _definitions.Adopt(updated, table, CancellationToken.None);
    }

    private void EnsureCanDropIndex(SqlCatalogTable table, SqlCatalogIndex index)
    {
        if (index.IsPrimaryKey)
        {
            throw new SqlExecutionException(SqlExecutionException.DependentObjectsCode, string.Format(
                System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PrimaryKeyIndexDrop, index.Name, table.Schema, table.Name));
        }

        if (index.Predicate is null && index.IsUnique)
        {
            EnsureNotReferenced(table, index);
        }
    }

    private void EnsureNotReferenced(SqlCatalogTable table, SqlCatalogIndex key)
    {
        foreach (var reference in IncomingReferences(table)
            .OrderBy(reference => reference.Child.Schema, StringComparer.Ordinal).ThenBy(reference => reference.Child.Name, StringComparer.Ordinal))
        {
            if (SameConstraintColumns(reference.Constraint.ReferencedColumns, key.ColumnNames))
            {
                throw new SqlExecutionException(SqlExecutionException.DependentObjectsCode, string.Format(
                    System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.KeyReferencedByForeignKey, key.Name, table.Schema, table.Name,
                    reference.Constraint.Name, reference.Child.Schema, reference.Child.Name));
            }
        }
    }

    /// <summary>
    /// Refuses to drop a column a constraint uses, naming the constraint to drop first, with
    /// the catalog's wording. A missing column and a primary-key column are left to the
    /// catalog's own refusals, which name them as such.
    /// </summary>
    private void EnsureCanDropColumn(SqlCatalogTable table, string columnName, CancellationToken cancellationToken)
    {
        int ordinal = -1;
        for (int index = 0; index < table.Columns.Count; index++)
        {
            if (string.Equals(table.Columns[index].Name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                ordinal = index;
                break;
            }
        }

        if (ordinal < 0 || table.PrimaryKeyColumns.Contains(columnName, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (var constraint in table.Constraints)
        {
            if (constraint.Columns.Contains(columnName, StringComparer.OrdinalIgnoreCase))
            {
                throw UsedByConstraint(constraint);
            }
        }

        foreach (var reference in IncomingReferences(table))
        {
            if (reference.Constraint.ReferencedColumns!.Contains(columnName, StringComparer.OrdinalIgnoreCase))
            {
                throw UsedByConstraint(reference.Constraint);
            }
        }

        // A table-level CHECK lists no columns; its bound predicate records every column it
        // reads. Binding the predicate without the column (binding only, as at load, so a
        // declaration rule tightened since the check was stored cannot block an unrelated
        // drop) backs that up, and either way the refusal names the CHECK, not the binder's
        // unknown column.
        var columns = table.Columns.Where((_, index) => index != ordinal).ToArray();
        foreach (var check in _definitions.Get(table, cancellationToken).Checks)
        {
            if (check.ColumnOrdinals.Contains(ordinal))
            {
                throw UsedByConstraint(check.Constraint);
            }

            // For a failed predicate the parsed column references suffice.
            if (check.Bound is SqlStoredDefinitionFailure)
            {
                continue;
            }

            try
            {
                _ = BindPersistedCheck(check.Predicate, new SqlCatalogTable(0, table.Schema, table.Name, columns),
                    _catalog.DefaultCollation, _definitions.Functions, check.Constraint.CheckFunctionCalls, cancellationToken);
            }
            catch (DatabaseException exception)
            {
                throw UsedByConstraint(check.Constraint, exception);
            }
        }

        DatabaseException UsedByConstraint(SqlCatalogConstraint constraint, Exception? cause = null)
            => DatabaseException.CreateEngineFailure(SqlExecutionException.DependentObjectsCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CatalogDropColumnCoreAsyncSqlCatalog2, columnName, constraint.Name), cause);
    }
}
