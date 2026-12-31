using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlCatalog
{
    // Before admission the executor rewrites the columns and supplies CHECK and partial
    // index predicates by name. A generation change asks it to prepare dependents again.
    internal ValueTask<SqlCatalogTable?> TryRenameAsync(SqlCatalogTable expected, string? columnName, string newName,
        IReadOnlyDictionary<string, string> checkExpressions, CancellationToken cancellationToken,
        IReadOnlyList<SqlCatalogColumn> rewrittenColumns, ulong? expectedGeneration,
        SqlCatalogView[]? rewrittenViews, SqlCatalogFunction[]? rewrittenFunctions, SqlCatalogScriptPublication? publication = null)
        => WriteAsync(() => RenameAttempt(expected, columnName, newName, checkExpressions, publication, cancellationToken,
            rewrittenColumns, expectedGeneration, rewrittenViews, rewrittenFunctions), cancellationToken);

    private SqlCatalogTable? RenameAttempt(SqlCatalogTable expected, string? columnName, string newName,
        IReadOnlyDictionary<string, string> checkExpressions, SqlCatalogScriptPublication? publication, CancellationToken cancellationToken,
        IReadOnlyList<SqlCatalogColumn> rewrittenColumns, ulong? expectedGeneration,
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
                throw new SqlDefinitionChangedException(expected);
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
            if (checks.Length + partials.Length != checkExpressions.Count || checks.Select(check => check.Name).Concat(partials.Select(index => index.Name))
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
                var columns = own ? rewrittenColumns : table.Columns;
                var replacement = new SqlCatalogTable(table.ObjectId, table.Schema, own && columnName is null ? newName : table.Name,
                    columns, own ? table.PrimaryKeyColumns.Select(RenameColumn).ToArray() : table.PrimaryKeyColumns,
                    table.Owner, table.OwningSchema, constraints, table.DroppedColumnOrdinals)
                {
                    ClusteredIndex = table.ClusteredIndex,
                    RowNumberIndex = table.RowNumberIndex,
                };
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
                        IsClustered = index.IsClustered,
                        Posting = index.Posting,
                        IncludedColumns = index.IncludedColumns.Count == 0 ? [] : index.IncludedColumns.Select(RenameColumn).ToArray()
                    };
                    if (replacement.IsClustered)
                    { tables.Single(item => item.Table.ObjectId == index.TableObjectId).Table.ClusteredIndex = replacement; }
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
                var tableSlots = tables.Select(item => new TableSlot(item.Table, _storage.WriteCatalogRecord(transaction, item.Old.Location, item.Record))).ToArray();
                var indexSlots = indexes.Select(item => new IndexSlot(item.Index, _storage.WriteCatalogRecord(transaction, item.Old.Location, item.Record))).ToArray();
                var viewSlots = views.Select(item => (item.Key, Slot: new DefinitionSlot<SqlCatalogView>(item.View,
                    _storage.WriteCatalogRecord(transaction, _views[item.Key].Location, item.Record)))).ToArray();
                var functionSlots = functions.Select(item => (item.Key, Slot: new DefinitionSlot<SqlCatalogFunction>(item.Function,
                    _storage.WriteCatalogRecord(transaction, _functions[item.Key].Location, item.Record)))).ToArray();
                ulong next = _nextObjectId;
                var owned = StageOwnedSequences(transaction, expected, tableSlots.Single(slot => slot.Table.ObjectId == expected.ObjectId).Table,
                    ref next, renamedColumn: columnName, newColumn: newName);
                var publishChange = StageCatalogChange(transaction, publication: publication,
                    actualObject: SqlObjectIdentity.Table(expected.Schema, expected.Name), retireDefinitions: functions.Length != 0);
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
