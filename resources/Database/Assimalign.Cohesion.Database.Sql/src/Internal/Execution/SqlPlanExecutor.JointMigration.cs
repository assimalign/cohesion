using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Metadata only. This runs in Build/open: never enumerate stored rows here.
    internal SqlJointMigrationPlan PlanJointMigration(SqlCompiledSchema schema, SqlMigrationScript script,
        CancellationToken cancellationToken, bool forceRewrite = false)
    {
        var names = script.Plan.Operations.Where(operation => operation.Kind is not (SqlSchemaMigrationOperationKind.AddDomain or SqlSchemaMigrationOperationKind.DropDomain))
            .Select(operation => operation.ParentName ?? operation.ObjectName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool IsTargetName(string schemaName, string name)
            => schemaName.Equals(SqlPlanner.DefaultSchema, StringComparison.OrdinalIgnoreCase) && names.Contains(name);
        bool IsTarget(SqlCatalogTable table) => IsTargetName(table.Schema, table.Name);
        var image = _catalog.CaptureSnapshot();
        var registrations = _indexManager.ExportRegistrations();
        var planner = new SqlPlanner(_catalog, null, _definitions.Functions, cancellationToken);
        var plans = schema.Tables.Where(table => names.Contains(table.Name)).Select(table =>
            (Declaration: table, Plan: (SqlCreateTablePlan)planner.Plan(
                SqlQueryRequest.FromSql(SqlSchemaStatementRenderer.CreateTable(table), null,
                    SqlQueryRequest.CeilingParserOptions).Statement.SqlExpression))).ToArray();
        var shapes = plans.Select((pair, index) =>
        {
            bool exists = image.TryGetTable(SqlPlanner.DefaultSchema, pair.Plan.Name, out var previous);
            var columns = exists && previous.HasGeneratedColumns
                ? PreserveJointGeneration(previous, pair.Plan.Columns, cancellationToken) : pair.Plan.Columns;
            return new SqlCatalogTable(exists ? previous.ObjectId : (ulong)long.MaxValue - (ulong)index,
                pair.Plan.Schema, pair.Plan.Name, columns, pair.Plan.PrimaryKey, DatabaseObjectOwner.Schema, schema.Name);
        }).ToArray();
        var dropped = image.Tables.Where(table => IsTarget(table) &&
            !schema.Tables.Any(target => target.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase))).ToArray();
        foreach (var table in dropped)
        {
            RefuseGeneratedReplacement(table);
            EnsureNoViewReads(table);
        }
        var all = image.Tables.Where(table => !IsTarget(table)).Concat(shapes).ToArray();
        var indexes = new List<SqlCatalogIndex>();
        var scripted = _catalog.Scripts.SelectMany(receipt => receipt.Objects).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < shapes.Length; i++)
        {
            var table = shapes[i];
            if (table.HasVirtualColumns)
            {
                foreach (var key in table.PrimaryKeyColumns) { SqlPlanner.RequireStoredKey(table.FindColumn(key)!); }
                foreach (var index in plans[i].Declaration.Indexes)
                {
                    foreach (var key in index.Columns) { SqlPlanner.RequireStoredKey(table.FindColumn(key)!); }
                }
            }
            if (table.PrimaryKeyColumns.Count != 0)
            {
                // The marker and columns identify the key tree. Inherit its generated
                // name so both kept heaps and rewrites retain the statement-visible name.
                var stored = image.TryGetTable(table.Schema, table.Name, out var keyed)
                    ? image.GetIndexes(keyed.ObjectId).FirstOrDefault(index => index.IsPrimaryKey &&
                        index.ColumnNames.SequenceEqual(table.PrimaryKeyColumns, StringComparer.OrdinalIgnoreCase))
                    : null;
                var declared = plans[i].Plan.Constraints.Select((definition, ordinal) => (definition, ordinal))
                    .FirstOrDefault(item => item.definition.Kind == SqlConstraintKind.PrimaryKey);
                string name = stored?.Name ?? (declared.definition is not null
                    ? ConstraintName(table, declared.definition, declared.ordinal) : $"PrimaryKey_{table.Name}");
                indexes.Add(new SqlCatalogIndex(table.ObjectId, name, table.PrimaryKeyColumns, true,
                    table.Owner, table.OwningSchema, isPrimaryKey: true));
            }
            foreach (var index in plans[i].Declaration.Indexes)
            {
                var predicate = index.Predicate is null ? null : SqlPartialIndexPredicate.Declare(table, index.Name, index.Columns,
                    index.IsUnique, SqlPersistedExpression.ParseDeclaration(index.Predicate, SqlQueryRequest.CeilingParserOptions),
                    _catalog.DefaultCollation, _definitions.Functions);
                indexes.Add(new SqlCatalogIndex(table.ObjectId, index.Name, index.Columns, index.IsUnique, table.Owner, table.OwningSchema,
                    predicate: predicate?.Predicate, predicateColumns: predicate?.PredicateColumns,
                    predicateFunctionCalls: predicate?.PredicateFunctionCalls,
                    keyOrders: index.KeyOrders.Select(order => (SqlCatalogIndexKeyOrder)order).ToArray()));
            }
            // Ad-hoc and script indexes are outside the typed document. Preserve them, or refuse
            // their invalidated dependency before reserving any physical work.
            if (image.TryGetTable(table.Schema, table.Name, out var old))
            {
                foreach (var index in image.GetIndexes(old.ObjectId).Where(index => index.Owner != DatabaseObjectOwner.Schema ||
                    scripted.Contains(SqlObjectIdentity.Index(old.Schema, old.Name, index.Name)) &&
                    !plans[i].Declaration.Indexes.Any(declared => declared.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase)) &&
                    !script.Plan.Operations.Any(operation => operation.Kind == SqlSchemaMigrationOperationKind.DropIndex &&
                        string.Equals(operation.ParentName, old.Name, StringComparison.OrdinalIgnoreCase) &&
                        operation.ObjectName.Equals(index.Name, StringComparison.OrdinalIgnoreCase))))
                {
                    foreach (var column in index.Dependencies)
                    {
                        if (table.FindColumn(column) is null)
                        { throw SqlCatalogException.IndexBlocksColumnDrop(old, index, column); }
                    }
                    string? retyped = index.PredicateColumns.FirstOrDefault(column =>
                        old.FindColumn(column)!.Type.Type != table.FindColumn(column)!.Type.Type);
                    indexes.Add(retyped is null ? index : RebindJointPredicate(table, index, retyped, cancellationToken));
                }
            }
        }
        var allIndexes = image.Tables.Where(table => !IsTarget(table)).SelectMany(table => image.GetIndexes(table.ObjectId))
            .Concat(indexes).ToArray();
        var result = new List<SqlJointMigrationTable>();
        for (int i = 0; i < shapes.Length; i++)
        {
            var provisional = shapes[i];
            image.TryGetTable(provisional.Schema, provisional.Name, out var old);
            var constraints = BindConstraints(provisional, plans[i].Plan.Constraints, preparedTables: all, preparedIndexes: allIndexes);
            var table = new SqlCatalogTable(provisional.ObjectId, provisional.Schema, provisional.Name, provisional.Columns,
                provisional.PrimaryKeyColumns, provisional.Owner, provisional.OwningSchema, constraints);
            var values = new SqlBoundExpression?[table.Columns.Count];
            for (int ordinal = 0; ordinal < values.Length; ordinal++)
            {
                var column = table.Columns[ordinal];
                if (old?.FindColumn(column.Name) is { } previous)
                {
                    bool changed = JointTypeChanged(previous, column);
                    if (changed) { EnsureNoViewReads(old, column.Name, rename: true); }
                    values[ordinal] = changed ? planner.PlanMigrationConversion(old, column) : new SqlBoundColumn(FindColumnOrdinal(old, column.Name));
                }
                else if (column.DefaultLiteral is not null)
                { values[ordinal] = BindDefaultExpression(column, "ADD COLUMN DEFAULT", _definitions.Functions, _catalog.DefaultCollation, cancellationToken, declaring: true); }
            }
            if (old is not null)
            {
                foreach (var column in old.Columns.Where(column => table.FindColumn(column.Name) is null))
                { EnsureNoViewReads(old, column.Name); }
            }
            var bound = _definitions.Get(table, cancellationToken);
            var evaluator = ExecutionEvaluator(null, cancellationToken);
            for (int ordinal = 0; ordinal < table.Columns.Count; ordinal++)
            {
                var column = table.Columns[ordinal];
                if (old?.FindColumn(column.Name) is { } previous && previous.DefaultLiteral == column.DefaultLiteral &&
                    previous.Type.Equals(column.Type) && previous.IsNullable == column.IsNullable &&
                    string.Equals(previous.DomainName, column.DomainName, StringComparison.OrdinalIgnoreCase)) { continue; }
                if (!(old is not null && table.Columns[ordinal].IsNullable && old.FindColumn(table.Columns[ordinal].Name) is null) &&
                    bound.DefaultValues[ordinal] is SqlBoundConstant constant && bound.DomainAt(ordinal) is { } domain)
                {
                    var row = new object?[table.Columns.Count];
                    row[ordinal] = constant.Value;
                    CheckDomain(table, domain, row, evaluator);
                }
            }
            var tableIndexes = indexes.Where(index => index.TableObjectId == table.ObjectId).ToArray();
            if (old is not null)
            {
                // GetIndexes follows the durable registration order after reopen.
                // Physical catalog slots can appear in a different order.
                // Preserve surviving names' relative order, then append additions in
                // plan order. Selection and declared/drop precedence remain unchanged.
                var order = _catalog.GetIndexes(old.ObjectId).Select((index, ordinal) => (index.Name, ordinal))
                    .ToDictionary(item => item.Name, item => item.ordinal, StringComparer.OrdinalIgnoreCase);
                tableIndexes = tableIndexes.OrderBy(index => order.GetValueOrDefault(index.Name, int.MaxValue)).ToArray();
            }
            // A keep promises identical stored values at identical physical ordinals.
            // Dropped components remain on kept owners; publication hides them. Appends
            // use frozen missing literals. X reservations exclude writers throughout
            // validation/publication, and stale writers retry against the new layout.
            var oldSurvivors = old?.Columns.Where(column => table.FindColumn(column.Name) is not null).ToArray() ?? [];
            bool keepsOwner = !forceRewrite && old is not null && table.PrimaryKeyColumns.SequenceEqual(old.PrimaryKeyColumns, StringComparer.OrdinalIgnoreCase) &&
                table.Columns.Take(oldSurvivors.Length).Select(column => column.Name)
                    .SequenceEqual(oldSurvivors.Select(column => column.Name), StringComparer.OrdinalIgnoreCase) &&
                table.Columns.Skip(oldSurvivors.Length).All(column => old.FindColumn(column.Name) is null && column.Identity is null) &&
                oldSurvivors.All(previous =>
                {
                    var column = table.FindColumn(previous.Name)!;
                    return !SqlMigrationScriptGenerator.RequiresTypeRewrite(previous.Type, previous.DomainName, column.Type, column.DomainName) &&
                        previous.Collation == column.Collation && previous.Identity == column.Identity;
                });
            if (!keepsOwner && old is not null) { RefuseGeneratedReplacement(old); }
            if (keepsOwner)
            {
                var columns = table.Columns.Select(column =>
                {
                    var previous = old!.FindColumn(column.Name);
                    bool sameDefault = previous is not null && previous.DefaultLiteral == column.DefaultLiteral;
                    return new SqlCatalogColumn(column.Name, column.Type, column.IsNullable, column.DefaultLiteral,
                        column.Collation, column.DomainName, sameDefault ? previous!.DefaultFunctionCalls : column.DefaultFunctionCalls,
                        previous?.Identity ?? column.Identity, previous is null ? column.DefaultLiteral : previous.MissingValueLiteral)
                        { RecastDefault = sameDefault && previous!.RecastDefault, Generation = column.Generation, Spatial = column.Spatial };
                }).ToArray();
                var droppedOrdinals = old!.DroppedColumnOrdinals.Concat(old.Columns.Select((column, ordinal) => (column, ordinal))
                    .Where(item => table.FindColumn(item.column.Name) is null).Select(item => old.GetPhysicalOrdinal(item.ordinal))).ToArray();
                table = new SqlCatalogTable(old.ObjectId, table.Schema, table.Name, columns, table.PrimaryKeyColumns,
                    table.Owner, table.OwningSchema, table.Constraints, droppedOrdinals);
                // Missing values are immutable even when the insert default changes.
                // Decode historical literals without the final assignment bounds.
                // The visible-row pass below enforces tightening, including missing tails.
                _definitions.Get(table, cancellationToken);
            }
            if (keepsOwner)
            {
                // Retain the registered spelling as well as its tree. SQL names
                // compare without case, while the physical manager keys are exact.
                var previousIndexes = image.GetIndexes(old!.ObjectId);
                tableIndexes = tableIndexes.Select(index => previousIndexes.FirstOrDefault(previous => SameJointIndex(index, previous)) ?? index).ToArray();
            }
            result.Add(new SqlJointMigrationTable(old, table, tableIndexes, values, keepsOwner));
        }
        bool KeepsReference(SqlCatalogTable child, SqlCatalogConstraint reference)
        {
            var childPlan = result.FirstOrDefault(item => item.Shape.Schema.Equals(child.Schema, StringComparison.OrdinalIgnoreCase) &&
                item.Shape.Name.Equals(child.Name, StringComparison.OrdinalIgnoreCase));
            var parentPlan = result.FirstOrDefault(item => item.Shape.Schema.Equals(reference.ReferencedSchema, StringComparison.OrdinalIgnoreCase) &&
                item.Shape.Name.Equals(reference.ReferencedTable, StringComparison.OrdinalIgnoreCase));
            if (IsTarget(child) && childPlan?.KeepsOwner != true ||
                IsTargetName(reference.ReferencedSchema!, reference.ReferencedTable!) && parentPlan?.KeepsOwner != true) { return false; }
            if (!image.TryGetTable(child.Schema, child.Name, out var oldChild) ||
                !oldChild.Constraints.Any(old => SameJointConstraint(reference, old))) { return false; }
            var finalChild = childPlan?.Shape ?? oldChild;
            var finalParent = parentPlan?.Shape ?? all.FirstOrDefault(table =>
                table.Schema.Equals(reference.ReferencedSchema, StringComparison.OrdinalIgnoreCase) &&
                table.Name.Equals(reference.ReferencedTable, StringComparison.OrdinalIgnoreCase));
            return finalParent is not null && finalChild.Constraints.Any(current => SameJointConstraint(reference, current)) &&
                !NeedsJointReferenceValidation(finalChild, reference, finalParent, indexes);
        }
        // Plan targets always reserve X. An omitted neighbour has the identical FK,
        // kept identities at both ends and unchanged matching parent key trees, so
        // every writable row still enforces the old/new constraint. FK probes acquire
        // adjacent IS before selecting a lookup tree (Constraints.cs); a wait releases
        // new grants and rediscovers incoming bindings/parents, and BindReference gives
        // changed descriptions new lookup keys. No retired handle survives that retry.
        var touched = image.Tables.Where(IsTarget).ToDictionary(table => table.ObjectId);
        foreach (var child in image.Tables.Concat(result.Select(table => table.Shape)))
        {
            foreach (var reference in child.Constraints.Where(constraint => constraint.Kind == SqlCatalogConstraintKind.Reference))
            {
                if (!IsTarget(child) && !IsTargetName(reference.ReferencedSchema!, reference.ReferencedTable!)) { continue; }
                if (KeepsReference(child, reference)) { continue; }
                if (image.TryGetTable(child.Schema, child.Name, out var liveChild)) { touched.TryAdd(liveChild.ObjectId, liveChild); }
                if (image.TryGetTable(reference.ReferencedSchema!, reference.ReferencedTable!, out var parent)) { touched.TryAdd(parent.ObjectId, parent); }
            }
        }
        // Validate incoming declarations against the final types/keys too.
        foreach (var child in all.Where(table => !IsTarget(table)))
        {
            foreach (var reference in child.Constraints.Where(constraint => constraint.Kind == SqlCatalogConstraintKind.Reference && IsTargetName(constraint.ReferencedSchema!, constraint.ReferencedTable!)))
            {
                var parent = all.FirstOrDefault(table => table.Schema.Equals(reference.ReferencedSchema, StringComparison.OrdinalIgnoreCase) && table.Name.Equals(reference.ReferencedTable, StringComparison.OrdinalIgnoreCase));
                if (parent is null) { throw new SqlExecutionException(SqlExecutionException.DependentObjectsCode, string.Format(CultureInfo.CurrentCulture, ErrorMessages.TableForeignKeyDependent, reference.ReferencedTable)); }
                for (int key = 0; key < reference.Columns.Count; key++)
                {
                    var childColumn = child.FindColumn(reference.Columns[key]);
                    var parentColumn = parent.FindColumn(reference.ReferencedColumns![key]);
                    if (childColumn is null || parentColumn is null)
                    { throw new SqlExecutionException(SqlExecutionException.DependentObjectsCode,
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogDropColumnCoreAsyncSqlCatalog2, reference.ReferencedColumns![key], reference.Name)); }
                    if (childColumn.Type.Type != parentColumn.Type.Type)
                    { throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyColumnTypes, reference.Name)); }
                    if (childColumn.Type.Type is DatabaseType.String or DatabaseType.Character &&
                        (childColumn.Collation ?? _catalog.DefaultCollation) != (parentColumn.Collation ?? _catalog.DefaultCollation))
                    { throw new SqlExecutionException(SqlExecutionException.CollationMismatchCode, string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyColumnCollations, reference.Name)); }
                }
                _ = new SqlBoundReference(child, reference, parent, _definitions);
                if (!allIndexes.Any(index => index.TableObjectId == parent.ObjectId && index.IsUnique && index.Predicate is null &&
                    SameConstraintColumns(index.ColumnNames, reference.ReferencedColumns!)))
                { throw new SqlExecutionException(SqlExecutionException.InvalidForeignKeyCode, string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyUniqueRequired, reference.Name)); }
            }
        }
        var droppedIndexes = dropped.ToDictionary(table => table.Name, table => _catalog.GetIndexes(table.ObjectId), StringComparer.OrdinalIgnoreCase);
        return new SqlJointMigrationPlan(result.ToArray(), dropped, droppedIndexes, touched.Values.OrderBy(table => table.ObjectId).ToArray());
    }

    private SqlCatalogIndex RebindJointPredicate(SqlCatalogTable table, SqlCatalogIndex index, string column,
        CancellationToken cancellationToken)
    {
        string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.PartialPredicateTypeChange, column, index.Name);
        if (index.Owner != DatabaseObjectOwner.Adhoc) { throw new SqlPlanningException("CS03083", message); }
        try
        {
            // The base type change replaces the heap and every index tree. Bind now
            // so the copy uses the target types and persists their overload identities.
            return SqlPartialIndexPredicate.Rebind(table, index, _catalog.DefaultCollation, _definitions.Functions, cancellationToken);
        }
        catch (DatabaseException failure) when (!DatabaseFailure.IsCorruption(failure) &&
            !failure.Diagnostics.Any(diagnostic => diagnostic.Code is { } code &&
                (code.StartsWith("CS06", StringComparison.Ordinal) || code.StartsWith("CK06", StringComparison.Ordinal))))
        {
            throw new SqlPlanningException("CS03083", message, innerException: failure);
        }
    }

    internal async Task ExecuteJointMigrationAsync(SqlJointMigrationPlan plan, SqlCompiledSchema schema,
        SqlStatementContext statement, Action<string> stage, CancellationToken cancellationToken)
    {
        var changed = plan.Tables.Where(table => table.Previous is not null && !table.KeepsOwner).ToArray();
        var keeping = plan.Tables.Where(table => table.KeepsOwner).ToArray();
        var previous = changed.Select(table => table.Previous!).ToArray();
        var prepared = new List<SqlCatalogTable>(plan.Tables.Length);
        var created = new List<SqlCatalogIndex>();
        var reservedTrees = new List<ulong>(keeping.Sum(item => item.Indexes.Length));
        var retiring = previous.Concat(plan.Dropped).ToArray();
        var oldIndexes = previous.SelectMany(table => _catalog.GetIndexes(table.ObjectId))
            .Concat(plan.Dropped.SelectMany(table => plan.DroppedIndexes[table.Name]))
            .Concat(keeping.SelectMany(item => _catalog.GetIndexes(item.Previous!.ObjectId)
                .Where(index => !item.Indexes.Any(current => current.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase))))).ToArray();
        var retiredIndexes = new Dictionary<SqlCatalogIndex, BTreeIndex>(ReferenceEqualityComparer.Instance);
        foreach (var index in oldIndexes.Where(index => retiring.Any(table => table.ObjectId == index.TableObjectId)))
        { if (_indexManager.TryGetIndex(index.TableObjectId, index.Name, out var tree)) { retiredIndexes.Add(index, tree); } }
        bool published = false;
        bool unconfirmed = false;
        var failures = new List<Exception>(3);
        try
        {
            // Validate new row constraints before allocating or building any trees.
            // Identity columns need no conversion or scan for an index-only change.
            foreach (var item in keeping)
            {
                var bound = _definitions.Get(item.Shape, cancellationToken);
                var evaluator = ExecutionEvaluator(null, cancellationToken, transactionTimestamp: statement.TransactionStart);
                for (int ordinal = 0; ordinal < item.Shape.Columns.Count; ordinal++)
                {
                    var column = item.Shape.Columns[ordinal];
                    if (!column.IsNullable || column.DomainName is null || item.Previous!.FindColumn(column.Name) is not null) { continue; }
                    var missingRow = new object?[item.Shape.Columns.Count];
                    missingRow[ordinal] = bound.MissingValues[ordinal] is { } missing ? DefaultValue(missing, cancellationToken) : null;
                    try { CheckDomains(bound, missingRow, evaluator, [ordinal]); }
                    catch (SqlConstraintViolationException)
                    {
                        // 49a permits an empty table even when its missing NULL fails
                        // a checked domain. A valid immutable missing value never scans.
                        if (Scan(item.Previous!, statement, cancellationToken, ConstraintCurrentSnapshot(statement)).Any()) { throw; }
                    }
                }
                if (!NeedsJointRowValidation(item.Previous!, item.Shape)) { continue; }
                var changedColumns = item.Shape.Columns.Select((column, ordinal) => (column, ordinal))
                    .Where(pair => NeedsJointColumnValidation(item.Previous!, pair.column)).Select(pair => pair.ordinal).ToArray();
                var domainColumns = changedColumns.Where(ordinal => item.Shape.Columns[ordinal].DomainName is not null).ToArray();
                long processed = 0;
                statement.ProvisioningProgress?.Invoke(0, null);
                foreach (var row in Scan(item.Shape, statement, cancellationToken, ConstraintCurrentSnapshot(statement)))
                {
                    foreach (int ordinal in changedColumns)
                    {
                        var column = item.Shape.Columns[ordinal];
                        if (column.IsVirtual)
                        {
                            if (!column.IsNullable)
                            { ValidateVirtualNotNull(column, bound.GenerationAt(ordinal), row.Values, evaluator); }
                            continue;
                        }
                        object? value = row.Values[ordinal];
                        object? converted = CoerceForColumn(value, column);
                        if (!Equals(SqlCharacter.Output(value), SqlCharacter.Output(converted)))
                        { throw new SqlExecutionException(SqlExecutionException.UnsupportedCode,
                            string.Format(CultureInfo.CurrentCulture, ErrorMessages.AlterColumnRewrite, column.Name)); }
                    }
                    CheckDomains(bound, row.Values, evaluator, domainColumns);
                    ValidateRows(item.Shape, [row.Values], statement, cancellationToken, checksOnly: true);
                    statement.ProvisioningProgress?.Invoke(++processed, null);
                }
                statement.ProvisioningProgress?.Invoke(processed, processed);
            }
            // Track candidates before commit as before, including a failure at gate
            // release after a durable reservation. Only admission refusal proves that
            // these prospective descriptions reserved nothing and may be removed.
            int beforeReservation = prepared.Count;
            await WithCatalogCheckpointAdmissionAsync(() => _catalog.ReserveStorageReplacement(previous, null, (table, id) =>
            {
                var shape = changed.First(item => item.Previous!.ObjectId == table.ObjectId).Shape;
                var replacement = WithOwner(shape, id);
                prepared.Add(replacement);
                return replacement;
            }, cancellationToken), statement, cancellationToken,
                () => prepared.RemoveRange(beforeReservation, prepared.Count - beforeReservation)).ConfigureAwait(false);
            foreach (var item in plan.Tables.Where(table => table.Previous is null))
            {
                int beforeNewReservation = prepared.Count;
                await WithCatalogCheckpointAdmissionAsync(() =>
                    _catalog.ReserveStorageReplacement([WithOwner(item.Shape, 0)], null,
                        (_, id) =>
                        {
                            var replacement = WithOwner(item.Shape, id);
                            prepared.Add(replacement);
                            return replacement;
                        }, cancellationToken, newTable: true), statement, cancellationToken,
                    () => prepared.RemoveRange(beforeNewReservation, prepared.Count - beforeNewReservation)).ConfigureAwait(false);
            }
            stage("OwnersDurable");
            var descriptions = prepared.Concat(keeping.Select(item => item.Shape)).SelectMany(table => plan.Tables.Single(item => item.Shape.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase)).Indexes
                .Select(index => index.WithTableObjectId(table.ObjectId))).ToArray();
            var roots = descriptions.Where(index => prepared.Any(table => table.ObjectId == index.TableObjectId)).ToArray();
            created.EnsureCapacity(roots.Length);
            var rootOwners = new Dictionary<SqlCatalogIndex, ulong>();
            foreach (var index in roots)
            {
                ulong owner = await WithCatalogCheckpointAdmissionAsync(() =>
                    _catalog.ReserveIndexTreeOwner(index.TableObjectId, cancellationToken), statement, cancellationToken).ConfigureAwait(false);
                rootOwners.Add(index, owner);
                reservedTrees.Add(owner);
                _catalog.BeginIndexBuild(owner);
            }
            foreach (var table in prepared)
            {
                await statement.Coordinator.LockManager.AcquireAsync(statement.DdlLockOwner, LockResource.Object(table.ObjectId),
                    LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
                _definitions.Get(table, cancellationToken);
            }
            statement.ObserveCopyJournalStart(_storage.JournalLength);
            statement.CheckCopySpace(roots.Length);
            long journalStart = 0;
            await WithCheckpointAdmissionAsync(() => statement.Coordinator.ApplyStatementAsync(statement.Transaction, async _ =>
            {
                statement.ObserveCopyJournalStart(_storage.JournalLength - 38);
                statement.CheckCopySpace(roots.Length);
                long allocationStart = statement.CaptureCopyAllocations();
                journalStart = _storage.JournalLength - 38; // Include this bracket's already appended Begin frame.
                foreach (var index in roots)
                {
                    var definition = new IndexDefinition(index.Name, index.Kind, index.IsUnique);
                    if (index.Posting is not null)
                    {
                        await _indexManager.CreatePostingAsync(statement.Transaction, index.TableObjectId, rootOwners[index],
                            definition, false, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _indexManager.CreateIndexAsync(statement.Transaction, index.TableObjectId,
                            definition, cancellationToken, rootOwners[index]).ConfigureAwait(false);
                    }
                    created.Add(index);
                }
                statement.AddCopyAllocations(allocationStart);
                return true;
            }, durable: true, cancellationToken, waitForAdmission: false), false, statement, cancellationToken).ConfigureAwait(false);
            await CheckpointReplacementCopyAsync(statement, journalStart, cancellationToken).ConfigureAwait(false);
            stage("TreesDurable");
            foreach (var item in keeping)
            {
                foreach (var index in item.Indexes.Where(index => !SameJointIndex(index, _catalog.GetIndexes(item.Previous!.ObjectId))))
                {
                    ulong owner = await WithCatalogCheckpointAdmissionAsync(() =>
                        _catalog.ReserveJointTreeOwner(item.Shape, cancellationToken), statement, cancellationToken).ConfigureAwait(false);
                    reservedTrees.Add(owner);
                    stage("BeforeTreeBuild");
                    await BuildDeferredIndexAsync(item.Shape, new IndexDefinition(index.Name, index.Kind, index.IsUnique),
                        index.ColumnNames.Select(name => FindColumnOrdinal(item.Shape, name)).ToArray(), statement,
                        () => { }, cancellationToken, index, owner).ConfigureAwait(false);
                    stage("AfterTreeBuild");
                }
            }
            if (keeping.Length != 0) { stage("KeepPrepared"); }
            foreach (var item in changed)
            {
                var table = prepared.Single(table => table.Name.Equals(item.Shape.Name, StringComparison.OrdinalIgnoreCase));
                var bound = _definitions.Get(table, cancellationToken);
                var evaluator = ExecutionEvaluator(null, cancellationToken, transactionTimestamp: statement.TransactionStart);
                await CopyReplacementRowsAsync(item.Previous!, table, descriptions.Where(index => index.TableObjectId == table.ObjectId).ToArray(), statement, values =>
                {
                    var converted = new object?[table.Columns.Count];
                    for (int ordinal = 0; ordinal < converted.Length; ordinal++)
                    { converted[ordinal] = CoerceForColumn(item.Values[ordinal] is { } expression ? evaluator.Evaluate(expression, values) : null, table.Columns[ordinal]); }
                    CheckDomains(bound, converted, evaluator);
                    ValidateRows(table, [converted], statement, cancellationToken, checksOnly: true);
                    return converted;
                }, cancellationToken).ConfigureAwait(false);
                stage("TablePrepared");
            }
            var preparedAll = prepared.Concat(keeping.Select(item => item.Shape)).ToArray();
            var replacedNames = retiring.Concat(keeping.Select(item => item.Previous!)).Select(table => (table.Schema, table.Name)).ToHashSet();
            var final = _catalog.Tables.Where(table => !replacedNames.Contains((table.Schema, table.Name))).Concat(preparedAll).ToArray();
            stage("Validating");
            await CheckMigrationAdmissionAsync(statement, cancellationToken).ConfigureAwait(false);
            var snapshot = ConstraintCurrentSnapshot(statement);
            foreach (var child in final)
            {
                foreach (var constraint in child.Constraints.Where(constraint => constraint.Kind == SqlCatalogConstraintKind.Reference))
                {
                    var parent = final.Single(table => table.Schema.Equals(constraint.ReferencedSchema, StringComparison.OrdinalIgnoreCase) && table.Name.Equals(constraint.ReferencedTable, StringComparison.OrdinalIgnoreCase));
                    if (!NeedsJointReferenceValidation(child, constraint, parent, descriptions)) { continue; }
                    var reference = BindReference(child, constraint, parent, statement, cancellationToken);
                    if (preparedAll.Contains(parent)) { ConstraintLookup(reference.ParentKey, statement, descriptions.Where(index => index.TableObjectId == parent.ObjectId).ToArray()); }
                    foreach (var row in Scan(child, statement, cancellationToken, snapshot))
                    {
                        var key = reference.ChildKey.Read(row.Values);
                        if (key.Any(value => value is null)) { continue; }
                        if (!FindConstraintRows(reference.ParentKey, key, statement, cancellationToken, snapshot).Any())
                        { throw Violation(child, constraint, key); }
                    }
                }
            }
            stage("Validated");
            await WithCheckpointAdmissionAsync(PublishAsync, true, statement, cancellationToken).ConfigureAwait(false);
            stage("Published");

            async ValueTask<bool> PublishAsync()
            {
                await _catalog.TruncateSnapshotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                TransactionContext? marker = null;
                try
                {
                    marker = await statement.Coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
                    stage("Publishing");
                    _indexManager.PreparePublication();
                    try
                    {
                        await _catalog.PublishStorageReplacementAsync(previous, null, prepared, descriptions, PublishedRegistrations(descriptions, includePrepared: true),
                            retiredIndexes, false, marker.Sequence, string.Empty, null, cancellationToken, definitionChange: true,
                            appliedSchema: new SqlCatalogSchemaState(schema.Hash, schema.CanonicalDocument, 0), dropped: plan.Dropped,
                            beforeTransaction: statement.CheckPublicationSpace, kept: keeping.Select(item => item.Shape).ToArray(),
                            treeOwners: reservedTrees,
                            publishTrees: _indexManager.PublishPrepared,
                            expectedKept: keeping.Select(item => item.Previous!).ToArray()).ConfigureAwait(false);
                    }
                    catch (Exception failure) when (SqlSchemaProvisioner.IsCommitUnconfirmed(failure))
                    {
                        throw new SqlCatalogException(SqlProvisioningCodes.JointUnconfirmed, ErrorMessages.JointPublicationUnconfirmed, failure);
                    }
                    published = true;
                    statement.Metrics.RecordSelfCommit();
                    stage("CatalogPublished");
                }
                finally
                {
                    try
                    {
                        if (marker is not null)
                        {
                            await statement.Coordinator.RollbackAsync(marker, CancellationToken.None).ConfigureAwait(false);
                            if (published) { _catalog.ReleaseTruncatePublication(retiring, marker.Sequence); }
                        }
                    }
                    finally { _catalog.TruncateSnapshotGate.Release(); }
                }
                return true;
            }
        }
        catch (Exception failure)
        {
            unconfirmed = SqlSchemaProvisioner.IsJointUnconfirmed(failure);
            failures.Add(failure);
            throw;
        }
        finally
        {
            // Keep the original preparation error if either mandatory cleanup fails.
            // The engine reserve survives both abandonment and publication, including
            // reclamation WAL and dirty pages written after this statement ends.
            int before = failures.Count;
            if (unconfirmed)
            {
                // End the failed attempt without abandoning trees whose publication
                // recovery must decide. A root failure may already have ended its id.
                foreach (ulong owner in reservedTrees)
                {
                    try { _catalog.EndIndexBuild(owner, false); }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                }
            }
            if (published)
            {
                try { stage("Cleanup"); await CheckMigrationAdmissionAsync(statement, cancellationToken).ConfigureAwait(false); }
                catch (Exception cleanup) { failures.Add(cleanup); }
            }
            try { if (!unconfirmed) { await RemoveDroppedIndexesAsync(statement, published ? oldIndexes : created, cancellationToken: CancellationToken.None).ConfigureAwait(false); } }
            catch (Exception cleanup) { failures.Add(cleanup); }
            if (!published && !unconfirmed)
            {
                try { _indexManager.DiscardPrepared(owner => _catalog.EndIndexBuild(owner, false)); }
                catch (Exception cleanup) { failures.Add(cleanup); }
                try { await _catalog.DiscardJointIntentAsync(CancellationToken.None, prepared, reservedTrees, drain: true).ConfigureAwait(false); }
                catch (Exception cleanup) { failures.Add(cleanup); }
                finally { _catalog.AbandonStorageReplacement(prepared); _catalog.AbandonJointTreeOwners(reservedTrees); }
            }
            if (failures.Count != before) { throw new AggregateException(failures); }
        }
    }

    // A typed column describes the storage shape only. Restore the SQL facet
    // before binding constraints, including foreign keys with assignment actions.
    private SqlCatalogColumn[] PreserveJointGeneration(SqlCatalogTable previous, IReadOnlyList<SqlCatalogColumn> target,
        CancellationToken cancellationToken)
    {
        var columns = target.ToArray();
        var ordinals = columns.Select((column, ordinal) => (column.Name, ordinal))
            .ToDictionary(pair => pair.Name, pair => pair.ordinal, StringComparer.OrdinalIgnoreCase);
        foreach (var assignment in _definitions.Get(previous, cancellationToken).Generated!)
        {
            var generated = previous.Columns[assignment.Ordinal];
            int ordinal = RequireSameType(generated);
            foreach (int input in assignment.Inputs) { RequireSameType(previous.Columns[input]); }
            if (columns[ordinal].DefaultLiteral is not null || columns[ordinal].Identity is not null)
            {
                throw JointGenerationDependency(previous, generated.Name);
            }
            columns[ordinal] = columns[ordinal].WithGeneration(generated.Generation);
        }
        return columns;

        int RequireSameType(SqlCatalogColumn column)
        {
            if (!ordinals.TryGetValue(column.Name, out int ordinal) || JointTypeChanged(column, columns[ordinal]))
            {
                throw JointGenerationDependency(previous, column.Name);
            }
            return ordinal;
        }
    }

    private static bool JointTypeChanged(SqlCatalogColumn previous, SqlCatalogColumn column)
        => previous.Type.Type != column.Type.Type || previous.Type.MaxLength != column.Type.MaxLength ||
            previous.Type.Precision != column.Type.Precision || previous.Type.Scale != column.Type.Scale ||
            !string.Equals(previous.DomainName, column.DomainName, StringComparison.OrdinalIgnoreCase) || previous.Collation != column.Collation;

    private static void RefuseGeneratedReplacement(SqlCatalogTable table)
    {
        if (table.HasGeneratedColumns)
        {
            throw JointGenerationDependency(table, table.Columns.First(column => column.Generation is not null).Name);
        }
    }

    private static SqlPlanningException JointGenerationDependency(SqlCatalogTable table, string column)
        => new(SqlExecutionException.DependentObjectsCode, string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.JointGeneratedDependency, table.Schema, table.Name, column));

    private static bool NeedsJointRowValidation(SqlCatalogTable previous, SqlCatalogTable target)
        => target.Columns.Any(column => NeedsJointColumnValidation(previous, column)) ||
            target.Constraints.Any(constraint => constraint.Kind == SqlCatalogConstraintKind.Check &&
                !previous.Constraints.Any(old => SameJointConstraint(constraint, old)));

    private static bool NeedsJointColumnValidation(SqlCatalogTable previous, SqlCatalogColumn column)
        => previous.FindColumn(column.Name) is { } old
            ? old.IsNullable && !column.IsNullable ||
                column.Type.MaxLength is { } length && (old.Type.MaxLength is null || length < old.Type.MaxLength) ||
                column.Type.Precision is { } precision && (old.Type.Precision is null || precision < old.Type.Precision) ||
                !string.Equals(old.DomainName, column.DomainName, StringComparison.OrdinalIgnoreCase)
            : !column.IsNullable;

    private bool NeedsJointReferenceValidation(SqlCatalogTable child, SqlCatalogConstraint constraint,
        SqlCatalogTable parent, IReadOnlyList<SqlCatalogIndex> descriptions)
    {
        if (!_catalog.TryGetTable(child.Schema, child.Name, out var oldChild) || child.ObjectId != oldChild.ObjectId ||
            !_catalog.TryGetTable(parent.Schema, parent.Name, out var oldParent) || parent.ObjectId != oldParent.ObjectId ||
            !oldChild.Constraints.Any(old => SameJointConstraint(constraint, old))) { return true; }
        var previous = _catalog.GetIndexes(parent.ObjectId).Where(index => index.IsUnique && index.Predicate is null &&
            SameConstraintColumns(index.ColumnNames, constraint.ReferencedColumns)).ToArray();
        var current = (descriptions.Any(index => index.TableObjectId == parent.ObjectId)
            ? descriptions.Where(index => index.TableObjectId == parent.ObjectId) : _catalog.GetIndexes(parent.ObjectId))
            .Where(index => index.IsUnique && index.Predicate is null && SameConstraintColumns(index.ColumnNames, constraint.ReferencedColumns)).ToArray();
        return previous.Length != current.Length || current.Any(index => !SameJointIndex(index, previous));
    }

    private static bool SameJointConstraint(SqlCatalogConstraint left, SqlCatalogConstraint right)
        => left.Kind == right.Kind && left.Name.Equals(right.Name, StringComparison.OrdinalIgnoreCase) &&
            left.Columns.SequenceEqual(right.Columns, StringComparer.OrdinalIgnoreCase) &&
            string.Equals(left.ReferencedSchema, right.ReferencedSchema, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(left.ReferencedTable, right.ReferencedTable, StringComparison.OrdinalIgnoreCase) &&
            left.ReferencedColumns.SequenceEqual(right.ReferencedColumns, StringComparer.OrdinalIgnoreCase) &&
            left.CheckExpression == right.CheckExpression && left.CheckFunctionCalls.SequenceEqual(right.CheckFunctionCalls) &&
            left.OnDelete == right.OnDelete && left.OnUpdate == right.OnUpdate &&
            left.IsDeferrable == right.IsDeferrable && left.InitiallyDeferred == right.InitiallyDeferred;

    private static SqlCatalogTable WithOwner(SqlCatalogTable shape, ulong id)
        => new(id, shape.Schema, shape.Name, shape.Columns, shape.PrimaryKeyColumns, shape.Owner, shape.OwningSchema, shape.Constraints);

    internal static bool SameJointIndex(SqlCatalogIndex index, IReadOnlyList<SqlCatalogIndex> previous)
        => previous.Any(old => SameJointIndex(index, old));

    private static bool SameJointIndex(SqlCatalogIndex index, SqlCatalogIndex old)
        => old.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase) && old.IsUnique == index.IsUnique &&
            old.Posting == index.Posting && old.IsPrimaryKey == index.IsPrimaryKey && old.Predicate == index.Predicate && old.KeyOrders.SequenceEqual(index.KeyOrders) &&
            old.ColumnNames.SequenceEqual(index.ColumnNames, StringComparer.OrdinalIgnoreCase) &&
            old.IncludedColumns.SequenceEqual(index.IncludedColumns, StringComparer.OrdinalIgnoreCase);

    private async ValueTask CheckMigrationAdmissionAsync(SqlStatementContext statement, CancellationToken token)
    {
        if (statement.CheckpointAdmission is null) { return; }
        await WithCheckpointAdmissionAsync(() =>
        {
            using var admission = TransactionCheckpointInterlock.ForStorage(_storage)
                .Enter("SqlMigration", cancellationToken: token, waitForAdmission: false);
            return new ValueTask<bool>(true);
        }, false, statement, token).ConfigureAwait(false);
    }
}
