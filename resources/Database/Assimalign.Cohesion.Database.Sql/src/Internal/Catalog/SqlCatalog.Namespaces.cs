using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlCatalog
{
    internal const int NamespaceRecordKind = 15;
    private readonly Dictionary<string, DefinitionSlot<SqlCatalogNamespace>> _namespaces = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<SqlCatalogNamespace>? _namespaceCapture;

    public IReadOnlyList<SqlCatalogNamespace> Namespaces
    {
        get { lock (_sync) { ThrowIfOffline(); return _namespaceCapture ??= Array.AsReadOnly(_namespaces.Values.Select(slot => slot.Value).ToArray()); } }
    }

    internal ValueTask CreateSchemaAsync(SqlCatalogNamespace schema,
        CancellationToken cancellationToken = default, SqlCatalogScriptPublication? publication = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return CreateDefinitionAsync(_namespaces, schema.Name, schema, NamespaceRecordKind,
            SqlCatalogJsonContext.Default.SqlCatalogNamespace, cancellationToken, publication, SqlObjectIdentity.Schema(schema.Name));
    }

    // Commit-time invariant guard. SQL admission uses the snapshot enumeration in
    // SqlPlanExecutor.Schemas.ObjectsInNamespace for RESTRICT, locks and ownership (#1124).
    private TableSlot[] ObjectsInNamespace(string name)
        => _tables.Values.Where(slot => slot.Table.Schema.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();

    internal ValueTask DropSchemaAsync(string name, bool cascade = false,
        CancellationToken cancellationToken = default, SqlCatalogScriptPublication? publication = null,
        IReadOnlyDictionary<ulong, BTreeIndex>? mainTrees = null)
        => WriteAsync(() => DropSchemaAttempt(name, cascade, publication, mainTrees, cancellationToken), cancellationToken);

    private void DropSchemaAttempt(string name, bool cascade, SqlCatalogScriptPublication? publication,
        IReadOnlyDictionary<ulong, BTreeIndex>? mainTrees, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();
        lock (Writer())
        {
            ThrowIfOffline();
            if (!_namespaces.TryGetValue(name, out var schema))
            {
                if (publication is not null) { CommitScriptAbsence(publication, SqlObjectIdentity.Schema(name), cancellationToken); return; }
                throw new SqlCatalogException("CS01028", string.Format(CultureInfo.CurrentCulture, ErrorMessages.EngineNamespaceMissing, name));
            }
            var sequences = _sequences.Values.Where(slot => slot.Value.Schema.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var objects = ObjectsInNamespace(name);
            var ids = objects.Select(slot => slot.Table.ObjectId).ToHashSet();
            var droppedViews = _views.Where(pair => pair.Value.Value.Schema.Equals(name, StringComparison.OrdinalIgnoreCase) || pair.Value.Value.TableDependencies.Any(ids.Contains)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            bool added;
            do
            {
                added = false;
                foreach (var pair in _views)
                { if (pair.Value.Value.Dependencies.Any(droppedViews.ContainsKey)) { added |= droppedViews.TryAdd(pair.Key, pair.Value); } }
            } while (added);
            if (!cascade && droppedViews.Count != 0) { RefuseViewDependency(droppedViews.Values.First().Value); }
            if (!cascade && (objects.Length != 0 || sequences.Any(slot => !IsOrphanSequence(slot.Value))))
            {
                throw new SqlCatalogException("CS03030", string.Format(CultureInfo.CurrentCulture, ErrorMessages.EngineNamespaceDependentObjects, schema.Value.Name));
            }
            foreach (var slot in objects) { EnsureNoFunctionReads(slot.Table); }
            foreach (var slot in droppedViews.Values) { EnsureNoFunctionReads(slot.Value); }
            var identities = objects.Select(slot => slot.Table.ObjectId).ToHashSet();
            bool ReferencesDropped(SqlCatalogConstraint constraint) => constraint.Kind == SqlCatalogConstraintKind.Reference &&
                constraint.ReferencedSchema!.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                objects.Any(slot => slot.Table.Name.Equals(constraint.ReferencedTable, StringComparison.OrdinalIgnoreCase));
            // A foreign key depends on its parent; its child table does not (PostgreSQL
            // src/backend/catalog/pg_constraint.c:304-324). Keep external tables and remove only the FK.
            var replacements = new List<(TableSlot Old, SqlCatalogTable Table, byte[] Record)>();
            foreach (var slot in _tables.Values.Where(slot => !identities.Contains(slot.Table.ObjectId) && slot.Table.Constraints.Any(ReferencesDropped)))
            {
                var table = slot.Table;
                var replacement = new SqlCatalogTable(table.ObjectId, table.Schema, table.Name, table.Columns, table.PrimaryKeyColumns,
                    table.Owner, table.OwningSchema, table.Constraints.Where(constraint => !ReferencesDropped(constraint)).ToArray(),
                    table.DroppedColumnOrdinals)
                {
                    ClusteredIndex = table.ClusteredIndex,
                    RowNumberIndex = table.RowNumberIndex,
                };
                replacements.Add((slot, replacement, EncodeTable(replacement)));
            }
            var indexes = identities.SelectMany(AllIndexSlots).ToArray();
            Write(0, cancellationToken, transaction =>
            {
                var pending = new Dictionary<ulong, (PageId PageId, int SlotIndex)>();
                var publishRegistrations = StageRegistrations(transaction, indexes, [], additionalOwners: objects.Length);
                var publishMainTrees = StageRetiredMainTrees(mainTrees);
                foreach (var slot in objects)
                {
                    var table = slot.Table;
                    pending.Add(table.ObjectId, _storage.WriteCatalogRecord(transaction, null, SqlReclamationRecord.Encode(table.ObjectId, table.Schema, table.Name)));
                    _storage.DeleteCatalogRecord(transaction, slot.Location.PageId, slot.Location.SlotIndex);
                }
                foreach (var slot in indexes) { _storage.DeleteCatalogRecord(transaction, slot.Location.PageId, slot.Location.SlotIndex); }
                var tableSlots = replacements.Select(item => new TableSlot(item.Table, _storage.WriteCatalogRecord(transaction, item.Old.Location, item.Record))).ToArray();
                foreach (var view in droppedViews.Values) { _storage.DeleteCatalogRecord(transaction, view.Location.PageId, view.Location.SlotIndex); }
                var defaults = StageSequenceDefaults(transaction, sequences.Select(slot => slot.Value).ToArray(), cascade, identities,
                    replacements.ToDictionary(item => item.Table.ObjectId, item => item.Table));
                foreach (var sequence in sequences) { DeleteSequence(transaction, sequence); }
                _storage.DeleteCatalogRecord(transaction, schema.Location.PageId, schema.Location.SlotIndex);
                var publishChange = StageCatalogChange(transaction, publication: publication, actualObject: SqlObjectIdentity.Schema(schema.Value.Name));
                return () =>
                {
                    publishChange();
                    publishRegistrations();
                    foreach (var key in droppedViews.Keys) { _views.Remove(key); }
                    foreach (var sequence in sequences)
                    {
                        RemoveSequence(sequence.Value);
                    }
                    _namespaces.Remove(name);
                    _namespaceCapture = null;
                    publishMainTrees();
                    foreach (var slot in objects)
                    {
                        _tables.Remove((slot.Table.Schema, slot.Table.Name));
                        _tableNames.Remove(slot.Table.ObjectId);
                        RemoveTableIndexes(slot.Table.ObjectId);
                        var location = pending[slot.Table.ObjectId];
                        _pendingReclamations.Add(slot.Table.ObjectId, new SqlReclamationIntent(location.PageId, location.SlotIndex));
                    }
                    foreach (var slot in tableSlots) { _tables[(slot.Table.Schema, slot.Table.Name)] = slot; }
                    foreach (var slot in defaults) { _tables[(slot.Table.Schema, slot.Table.Name)] = slot; }
                };
            });
        }
        IndexReclamationRequested?.Invoke();
    }

    private void LoadNamespace(string json, (PageId PageId, int SlotIndex) location)
    {
        try
        {
            var value = JsonSerializer.Deserialize(json, SqlCatalogJsonContext.Default.SqlCatalogNamespace);
            if (value is null || !_namespaces.TryAdd(value.Name, new DefinitionSlot<SqlCatalogNamespace>(value, location)))
            {
                throw new SqlCatalogException("CS06059", ErrorMessages.NamespaceRecordMalformed);
            }
        }
        catch (Exception failure) when (failure is JsonException or ArgumentException)
        {
            throw new SqlCatalogException("CS06059", ErrorMessages.NamespaceRecordMalformed);
        }
    }
}
