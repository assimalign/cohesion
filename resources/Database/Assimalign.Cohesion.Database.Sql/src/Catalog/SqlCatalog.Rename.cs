using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    /// <summary>
    /// Renames a table within its schema and its dependent foreign-key metadata in one catalog transaction.
    /// </summary>
    /// <param name="expected">The current immutable table definition; a stale definition is refused.</param>
    /// <param name="newName">The unqualified new name.</param>
    /// <param name="checkExpressions">Canonical rewritten CHECK and partial-index predicates, keyed by their unique names, for the renamed table.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The durably published table definition.</returns>
    /// <exception cref="ArgumentException">A required name is blank.</exception>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="SqlCatalogException">The definition is stale, a name collides, or predicate metadata is incomplete or too large.</exception>
    /// <exception cref="DatabaseTypeException">Metadata text contains invalid UTF-16.</exception>
    /// <exception cref="StorageException">The catalog cannot persist the change.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before publication.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask<SqlCatalogTable> RenameTableAsync(
        SqlCatalogTable expected,
        string newName,
        IReadOnlyDictionary<string, string> checkExpressions,
        CancellationToken cancellationToken = default)
    {
        return RenameCoreAsync(expected, null, newName, checkExpressions, null, cancellationToken);
    }

    /// <summary>
    /// Renames a table within its schema and its dependent foreign-key metadata in one catalog transaction.
    /// </summary>
    /// <param name="expected">The current immutable table definition; a stale definition is refused.</param>
    /// <param name="newName">The unqualified new name.</param>
    /// <param name="checkExpressions">Canonical rewritten CHECK and partial-index predicates, keyed by their unique names, for the renamed table.</param>
    /// <param name="publication">The expected script target and exact preceding receipt and generation.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The durably published table definition.</returns>
    /// <exception cref="ArgumentException">A required name is blank.</exception>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="SqlCatalogException">The definition is stale, a name collides, or predicate metadata is incomplete or too large.</exception>
    /// <exception cref="DatabaseTypeException">Metadata text contains invalid UTF-16.</exception>
    /// <exception cref="StorageException">The catalog cannot persist the change.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before publication.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask<SqlCatalogTable> RenameTableAsync(
        SqlCatalogTable expected,
        string newName,
        IReadOnlyDictionary<string, string> checkExpressions,
        SqlCatalogScriptPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return RenameCoreAsync(expected, null, newName, checkExpressions, publication, cancellationToken);
    }

    /// <summary>
    /// Renames a column and its dependent foreign-key and index metadata in one catalog transaction.
    /// </summary>
    /// <param name="expected">The current immutable table definition; a stale definition is refused.</param>
    /// <param name="columnName">The existing column name.</param>
    /// <param name="newName">The unqualified new name.</param>
    /// <param name="checkExpressions">Canonical rewritten CHECK and partial-index predicates, keyed by their unique names, for the renamed table.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The durably published table definition.</returns>
    /// <exception cref="ArgumentException">A required name is blank.</exception>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="SqlCatalogException">The definition is stale, a name collides, or predicate metadata is incomplete or too large.</exception>
    /// <exception cref="DatabaseTypeException">Metadata text contains invalid UTF-16.</exception>
    /// <exception cref="StorageException">The catalog cannot persist the change.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before publication.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask<SqlCatalogTable> RenameColumnAsync(
        SqlCatalogTable expected,
        string columnName,
        string newName,
        IReadOnlyDictionary<string, string> checkExpressions,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        return RenameCoreAsync(expected, columnName, newName, checkExpressions, null, cancellationToken);
    }

    /// <summary>
    /// Renames a column and its dependent foreign-key and index metadata in one catalog transaction.
    /// </summary>
    /// <param name="expected">The current immutable table definition; a stale definition is refused.</param>
    /// <param name="columnName">The existing column name.</param>
    /// <param name="newName">The unqualified new name.</param>
    /// <param name="checkExpressions">Canonical rewritten CHECK and partial-index predicates, keyed by their unique names, for the renamed table.</param>
    /// <param name="publication">The expected script target and exact preceding receipt and generation.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The durably published table definition.</returns>
    /// <exception cref="ArgumentException">A required name is blank.</exception>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="SqlCatalogException">The definition is stale, a name collides, or predicate metadata is incomplete or too large.</exception>
    /// <exception cref="DatabaseTypeException">Metadata text contains invalid UTF-16.</exception>
    /// <exception cref="StorageException">The catalog cannot persist the change.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before publication.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask<SqlCatalogTable> RenameColumnAsync(
        SqlCatalogTable expected,
        string columnName,
        string newName,
        IReadOnlyDictionary<string, string> checkExpressions,
        SqlCatalogScriptPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        return RenameCoreAsync(expected, columnName, newName, checkExpressions, publication, cancellationToken);
    }

    // Direct catalog callers supply no dependent image, so a generation retry cannot occur.
    private ValueTask<SqlCatalogTable> RenameCoreAsync(SqlCatalogTable expected, string? columnName, string newName,
        IReadOnlyDictionary<string, string> checkExpressions, SqlCatalogScriptPublication? publication, CancellationToken cancellationToken)
        => WriteAsync(() => RenameCoreAttempt(expected, columnName, newName, checkExpressions, publication, cancellationToken,
            null, null, null, null)!, cancellationToken);

    internal ValueTask<SqlCatalogTable?> TryRenameAsync(SqlCatalogTable expected, string? columnName, string newName,
        IReadOnlyDictionary<string, string> checkExpressions, SqlCatalogScriptPublication? publication, CancellationToken cancellationToken,
        IReadOnlyList<SqlCatalogColumn> rewrittenColumns, ulong? expectedGeneration,
        SqlCatalogView[]? rewrittenViews, SqlCatalogFunction[]? rewrittenFunctions)
        => WriteAsync(() => RenameCoreAttempt(expected, columnName, newName, checkExpressions, publication, cancellationToken,
            rewrittenColumns, expectedGeneration, rewrittenViews, rewrittenFunctions), cancellationToken);

    private SqlCatalogTable? RenameCoreAttempt(SqlCatalogTable expected, string? columnName, string newName,
        IReadOnlyDictionary<string, string> checkExpressions, SqlCatalogScriptPublication? publication, CancellationToken cancellationToken,
        IReadOnlyList<SqlCatalogColumn>? rewrittenColumns, ulong? expectedGeneration,
        SqlCatalogView[]? rewrittenViews, SqlCatalogFunction[]? rewrittenFunctions)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(checkExpressions);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        cancellationToken.ThrowIfCancellationRequested();
        lock (Writer())
        {
            ThrowIfOffline();
            if (!_tables.TryGetValue((expected.Schema, expected.Name), out var original) || !ReferenceEquals(original.Table, expected))
            {
                throw new SqlCatalogException("CS04064", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogRenameCoreAsyncSqlCatalog, expected.Schema, expected.Name));
            }
            if (expectedGeneration is null) { EnsureNoViewReads(expected, columnName, rename: true); }
            else if (expectedGeneration != DdlGeneration) { return null; }
            if (columnName is null)
            {
                if (RelationExists(expected.Schema, newName))
                {
                    if (_sequences.ContainsKey((expected.Schema, newName))) { throw RelationNameCollision(expected.Schema, newName); }
                    throw new SqlCatalogException("CS03049", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.RenameTableCollision, expected.Schema, newName));
                }
            }
            else
            {
                if (expected.FindColumn(columnName) is null)
                {
                    throw new SqlCatalogException("CS01015", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnNameMissing, expected.Schema, expected.Name, columnName));
                }
                if (expected.FindColumn(newName) is not null)
                {
                    throw new SqlCatalogException("CS03061", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.RenameColumnCollision, newName, expected.Name));
                }
            }
            var checks = expected.Constraints.Where(constraint => constraint.Kind == SqlCatalogConstraintKind.Check).ToArray();
            var partials = IndexSlots(expected.ObjectId).Where(slot => slot.Index.Predicate is not null).Select(slot => slot.Index).ToArray();
            if (expected.HasGeneratedColumns && rewrittenColumns is null ||
                checks.Length + partials.Length != checkExpressions.Count || checks.Select(check => check.Name).Concat(partials.Select(index => index.Name))
                .Any(name => !checkExpressions.TryGetValue(name, out var text) || string.IsNullOrWhiteSpace(text)))
            {
                throw new SqlCatalogException("CS05060", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogRenameCoreAsyncSqlCatalog2, expected.Name));
            }

            string RenameColumn(string name) => columnName is not null && string.Equals(name, columnName, StringComparison.OrdinalIgnoreCase) ? newName : name;
            bool References(SqlCatalogConstraint constraint) => constraint.Kind == SqlCatalogConstraintKind.Reference &&
                string.Equals(constraint.ReferencedSchema, expected.Schema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(constraint.ReferencedTable, expected.Name, StringComparison.OrdinalIgnoreCase);
            var tables = new List<(TableSlot Old, SqlCatalogTable Table, byte[] Record)>();
            foreach (var slot in _tables.Values)
            {
                bool own = ReferenceEquals(slot, original);
                if (!own && !slot.Table.Constraints.Any(References)) { continue; }
                var table = slot.Table;
                var constraints = table.Constraints.Select(constraint => new SqlCatalogConstraint(constraint.Name, constraint.Kind,
                    own ? constraint.Columns.Select(RenameColumn).ToArray() : constraint.Columns,
                    constraint.IsDeferrable, constraint.InitiallyDeferred, constraint.ReferencedSchema,
                    References(constraint) && columnName is null ? newName : constraint.ReferencedTable,
                    References(constraint) ? constraint.ReferencedColumns.Select(RenameColumn).ToArray() : constraint.ReferencedColumns,
                    own && constraint.Kind == SqlCatalogConstraintKind.Check ? checkExpressions[constraint.Name] : constraint.CheckExpression,
                    constraint.OnDelete, constraint.CheckFunctionCalls, constraint.OnUpdate)).ToArray();
                var columns = own && rewrittenColumns is not null ? rewrittenColumns :
                    own && columnName is not null ? table.Columns.Select(column => new SqlCatalogColumn(
                    RenameColumn(column.Name), column.Type, column.IsNullable, column.DefaultLiteral, column.Collation,
                    column.DomainName, column.DefaultFunctionCalls, column.Identity, column.MissingValueLiteral) { RecastDefault = column.RecastDefault, Spatial = column.Spatial }).ToArray() : table.Columns;
                var replacement = new SqlCatalogTable(table.ObjectId, table.Schema, own && columnName is null ? newName : table.Name,
                    columns, own ? table.PrimaryKeyColumns.Select(RenameColumn).ToArray() : table.PrimaryKeyColumns,
                    table.Owner, table.OwningSchema, constraints, table.DroppedColumnOrdinals);
                ValidateColumns(replacement.Schema, replacement.Name, replacement.Columns, replacement.PrimaryKeyColumns);
                ValidateConstraints(replacement);
                tables.Add((slot, replacement, EncodeTable(replacement)));
            }
            var indexes = new List<(IndexSlot Old, SqlCatalogIndex Index, byte[] Record)>();
            if (columnName is not null || partials.Length > 0)
            {
                foreach (var slot in IndexSlots(expected.ObjectId))
                {
                    var index = slot.Index;
                    var replacement = new SqlCatalogIndex(index.TableObjectId, index.Name, index.ColumnNames.Select(RenameColumn).ToArray(),
                        index.IsUnique, index.Owner, index.OwningSchema, index.IsPrimaryKey,
                        index.Predicate is null ? null : checkExpressions[index.Name], index.PredicateColumns.Select(RenameColumn).ToArray(), index.PredicateFunctionCalls, index.KeyOrders)
                    {
                        Posting = index.Posting,
                        IncludedColumns = index.IncludedColumns.Count == 0 ? [] : index.IncludedColumns.Select(RenameColumn).ToArray()
                    };
                    indexes.Add((slot, replacement, EncodeIndex(replacement)));
                }
            }
            // Encode every record before the first write. Cache publication follows the one durable commit.
            var views = (rewrittenViews ?? []).Select(view =>
            {
                string key = SqlObjectIdentity.View(view.Schema, view.Name);
                byte[] record = new DatabaseKeyWriter().AppendInt32(viewRecordKind)
                    .AppendString(JsonSerializer.Serialize(SqlViewRecord.From(view), SqlCatalogJsonContext.Default.SqlViewRecord), Collation.Binary).ToArray();
                if (record.Length > maximumPayloadSize) { throw new SqlCatalogException("CS03033", SizeRefusal(ErrorMessages.ViewRecordTooLarge)); }
                return (Key: key, View: view, Record: record);
            }).ToArray();
            var functions = (rewrittenFunctions ?? []).Select(function =>
            {
                byte[] record = new DatabaseKeyWriter().AppendInt32(functionRecordKind)
                    .AppendString(JsonSerializer.Serialize(function, SqlCatalogJsonContext.Default.SqlCatalogFunction), Collation.Binary).ToArray();
                if (record.Length > maximumPayloadSize)
                {
                    throw new SqlCatalogException("CS05042", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        ErrorMessages.CreateDefinitionAsyncSqlCatalog, function.Signature, maximumPayloadSize));
                }
                return (Key: function.Signature, Function: function, Record: record);
            }).ToArray();
            Write(unchecked((long)expected.ObjectId), cancellationToken, transaction =>
            {
                var tableSlots = tables.Select(item => new TableSlot(item.Table, _storage.Upsert(transaction, metadataOwner, item.Old.Location, item.Record))).ToArray();
                var indexSlots = indexes.Select(item => new IndexSlot(item.Index, _storage.Upsert(transaction, metadataOwner, item.Old.Location, item.Record))).ToArray();
                var viewSlots = views.Select(item => (item.Key, Slot: new DefinitionSlot<SqlCatalogView>(item.View,
                    _storage.Upsert(transaction, metadataOwner, _views[item.Key].Location, item.Record)))).ToArray();
                var functionSlots = functions.Select(item => (item.Key, Slot: new DefinitionSlot<SqlCatalogFunction>(item.Function,
                    _storage.Upsert(transaction, metadataOwner, _functions[item.Key].Location, item.Record)))).ToArray();
                ulong next = _nextObjectId;
                var owned = StageOwnedSequences(transaction, expected, tableSlots.Single(slot => slot.Table.ObjectId == expected.ObjectId).Table,
                    ref next, renamedColumn: columnName, newColumn: newName);
                var publishChange = StageCatalogChange(transaction, publication: publication, actualObject: SqlObjectIdentity.Table(expected.Schema, expected.Name));
                return () =>
                {
                    publishChange();
                    owned();
                    _tables.Remove((expected.Schema, expected.Name));
                    foreach (var slot in tableSlots)
                    {
                        _tables[(slot.Table.Schema, slot.Table.Name)] = slot;
                        _tableNames[slot.Table.ObjectId] = (slot.Table.Schema, slot.Table.Name);
                    }
                    foreach (var slot in indexSlots) { SetIndexSlot(slot); }
                    foreach (var slot in viewSlots) { _views[slot.Key] = slot.Slot; }
                    foreach (var slot in functionSlots) { _functions[slot.Key] = slot.Slot; }
                };
            });
            return tables.Single(item => item.Table.ObjectId == expected.ObjectId).Table;
        }
    }
}
