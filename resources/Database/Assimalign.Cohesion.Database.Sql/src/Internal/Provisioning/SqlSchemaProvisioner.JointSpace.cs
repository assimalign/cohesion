using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlSchemaProvisioner
{
    internal const long JointCopyCheckpointBytes = 16L * 1024 * 1024;
    internal long JointCopyCheckpointThreshold { get; private set; } = JointCopyCheckpointBytes;
    private long _jointMinimumPages;
    private long _jointReserveBase;
    private long _jointReclamationLimit;
    private long _jointReclamationOwners;
    private long _jointMinimumReclamationBytes;

    // One new page per 3 KiB kind-9 chunk, plus image/delta frames for both
    // deleting the old intent and writing its replacement. Old pages are already
    // allocated; only their WAL is additional (38-byte frames, 8-byte base LSN).
    // Four pages cover directory/counter churn.
    // The extra MiB covers allocation/checkpoint headers and record encoding slack.
    // This work depends on declaration size, never stored table size.
    private static long JointSpaceFloor(SqlCatalogPendingMigration intent)
    {
        long bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(intent, SqlCatalogJsonContext.Default.SqlCatalogPendingMigration));
        return checked(1024 * 1024 + (DivideUp(bytes, 3 * 1024) + 4) * (5 * Page.Size + 168));
    }

    private void CheckJointSpace(long need, long? availableAtBoundary = null)
    {
        long available = availableAtBoundary ?? _database.Engine.GetAvailableMigrationBytes(_database.Name);
        if (available >= need) { return; }
        string message = string.Format(System.Globalization.CultureInfo.InvariantCulture,
            ErrorMessages.JointSpaceInsufficient, need, available);
        throw CodedMigrationFailure(SqlProvisioningCodes.JointFailed, message);
    }

    private void AdmitJointSpace(SqlJointMigrationPlan plan, SqlCatalogPendingMigration intent, CancellationToken token, long? availableBeforeIntent = null)
    {
        JointSpaceCounting?.Invoke();
        long replacementPages = 0, actualIndexPages = 0, oldPages = 0, maximumChunkTouches = 0, totalTouches = 0, chunks = 1, roots = 0;
        var registrations = _database.IndexManager.ExportRegistrations();
        var registeredHeapPages = new HashSet<long>();
        var retiredHeaps = plan.Tables.Where(item => item.Previous is not null && !item.KeepsOwner)
            .Select(item => item.Previous!.ObjectId).Concat(plan.Dropped.Select(table => table.ObjectId)).ToHashSet();
        checked
        {
            foreach (var item in plan.Tables)
            {
                token.ThrowIfCancellationRequested();
                long heapPages = 0, rows = 0, recordBytes = 0;
                long[] columnBytes = item.Previous is null ? [] : new long[item.Previous.Columns.Count];
                long[] keyColumnBytes = new long[columnBytes.Length];
                long[] nonNullRows = new long[columnBytes.Length];
                var trees = new Dictionary<string, (long Pages, int Height, long Bytes)>(StringComparer.OrdinalIgnoreCase);
                // Metadata/validation-only keeps allocate no heap or trees. Admission
                // depends on declaration size, without visiting a 500M-row heap.
                if (item.KeepsOwner && item.Indexes.All(index => SqlPlanExecutor.SameJointIndex(index, _catalog.GetIndexes(item.Previous!.ObjectId))))
                {
                    // Dropped trees have separate owners. Charge their exact retired
                    // pages without scanning or rewriting the retained heap.
                    foreach (var registration in registrations.Where(value => value.ObjectId == item.Previous!.ObjectId &&
                        _database.IndexManager.PageOwner(value) != item.Previous!.ObjectId &&
                        !item.Indexes.Any(index => index.Name.Equals(value.Definition.Name, StringComparison.OrdinalIgnoreCase))))
                    {
                        var size = CountJointIndexPages(registration.RootPageId, _database.IndexManager.PageOwner(registration), token);
                        actualIndexPages += size.Pages;
                        oldPages += size.Pages;
                    }
                    continue;
                }
                if (item.Previous is { } previous)
                {
                    var missing = _database.Definitions.Get(previous, token).MissingValues;
                    var missingWidths = previous.Columns.Select((column, ordinal) =>
                    {
                        var writer = new DatabaseKeyWriter();
                        SqlRowCodec.AppendValue(writer, column.Type.Type, missing[ordinal] is SqlBoundConstant value ? value.Value : null);
                        return writer.ToArray().Length;
                    }).ToArray();
                    int[]? jsonbKeyWidths = null;
                    for (int ordinal = 0; ordinal < previous.Columns.Count; ordinal++)
                    {
                        var column = previous.Columns[ordinal];
                        if (column.Type.Type != DatabaseType.JsonBinary) { continue; }
                        foreach (var index in item.Indexes)
                        {
                            if (!index.ColumnNames.Contains(column.Name, StringComparer.OrdinalIgnoreCase)) { continue; }
                            jsonbKeyWidths ??= new int[previous.Columns.Count];
                            var key = new DatabaseKeyWriter();
                            SqlRowCodec.AppendKeyValue(key, DatabaseType.JsonBinary,
                                missing[ordinal] is SqlBoundConstant constant ? constant.Value : null, Collation.Binary);
                            jsonbKeyWidths[ordinal] = key.Length;
                            break;
                        }
                    }
                    heapPages = _database.DataStorage.GetOwnerPages(previous.ObjectId).Count;
                    if (!item.KeepsOwner) { oldPages += heapPages; }
                    using var units = _database.DataStorage.GetUnitIterator(previous.ObjectId);
                    while (units.Next(out var unit))
                    {
                        token.ThrowIfCancellationRequested();
                        // The owner-scoped iterator confirms each private byte copy
                        // against pruning/rollback. A measured JSONB key needs its structural bytes.
                        rows++;
                        recordBytes += unit.Data.Length + 4;
                        try { CountJointColumnBytes(unit.Data.Span, previous, columnBytes, keyColumnBytes, missingWidths, nonNullRows, jsonbKeyWidths); }
                        catch (DatabaseTypeException defect)
                        { throw new StorageCorruptionException(unit.PageId, unit.SlotIndex, ErrorMessages.JointIndexShapeInvalid, defect); }
                    }
                    foreach (var registration in registrations.Where(value => value.ObjectId == previous.ObjectId))
                    {
                        ulong pageOwner = _database.IndexManager.PageOwner(registration);
                        var size = CountJointIndexPages(registration.RootPageId, pageOwner, token,
                            retiredHeaps.Contains(pageOwner) ? registeredHeapPages : null);
                        trees.Add(registration.Definition.Name, size);
                        actualIndexPages += size.Pages;
                        if (!item.KeepsOwner || _database.IndexManager.PageOwner(registration) != previous.ObjectId &&
                            !item.Indexes.Any(index => index.Name.Equals(registration.Definition.Name, StringComparison.OrdinalIgnoreCase) &&
                                SqlPlanExecutor.SameJointIndex(index, _catalog.GetIndexes(previous.ObjectId))))
                        { oldPages += size.Pages; }
                    }
                    long newBytes = 29 * rows;
                    for (int column = 0; column < item.Shape.Columns.Count; column++)
                    { newBytes += JointColumnBytes(item, column, columnBytes, nonNullRows, rows); }
                    if (!item.KeepsOwner) { replacementPages += recordBytes == 0 ? 0 : DivideUp(heapPages * Math.Max(recordBytes, newBytes), recordBytes); }
                }
                // Empty/new tables allocate no heap until an application writes them.
                long touchesPerRow = item.KeepsOwner ? 0 : 2;
                int built = 0;
                foreach (var index in item.Indexes.Where(index => !item.KeepsOwner || !SqlPlanExecutor.SameJointIndex(index, _catalog.GetIndexes(item.Previous!.ObjectId))))
                {
                    built++;
                    long pages;
                    int height = 1;
                    var old = item.Previous is null || item.KeepsOwner ? null : _catalog.GetIndexes(item.Previous.ObjectId)
                        .FirstOrDefault(value => value.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase) &&
                            value.ColumnNames.SequenceEqual(index.ColumnNames, StringComparer.OrdinalIgnoreCase) &&
                            value.IncludedColumns.SequenceEqual(index.IncludedColumns, StringComparer.OrdinalIgnoreCase));
                    if (old is not null && trees.TryGetValue(old.Name, out var size))
                    {
                        long newBytes = size.Bytes + index.ColumnNames.Sum(name =>
                        {
                            int ordinal = item.Shape.Columns.ToList().FindIndex(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                            int oldOrdinal = item.Previous!.Columns.ToList().FindIndex(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                            return TargetKeyBytes(ordinal) - keyColumnBytes[oldOrdinal];
                        });
                        foreach (string name in index.IncludedColumns)
                        {
                            int ordinal = SqlPlanExecutor.FindColumnOrdinal(item.Shape, name);
                            int oldOrdinal = SqlPlanExecutor.FindColumnOrdinal(item.Previous!, name);
                            newBytes += JointColumnBytes(item, ordinal, columnBytes, nonNullRows, rows) - columnBytes[oldOrdinal];
                        }
                        pages = size.Bytes == 0 ? size.Pages : DivideUp(size.Pages * Math.Max(size.Bytes, newBytes), size.Bytes);
                        height = size.Height;
                    }
                    else
                    {
                        // New trees: 50% leaf occupancy, 28 bytes per MVCC entry/slot,
                        // then internal levels at minimum fanout three (1024-byte keys).
                        long keyBytes = 28 * rows + index.ColumnNames.Sum(name => TargetKeyBytes(
                            item.Shape.Columns.ToList().FindIndex(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase))));
                        if (index.IncludedColumns.Count != 0)
                        {
                            keyBytes += 2 * rows;
                            foreach (string name in index.IncludedColumns)
                            {
                                keyBytes += JointColumnBytes(item, SqlPlanExecutor.FindColumnOrdinal(item.Shape, name),
                                    columnBytes, nonNullRows, rows);
                            }
                        }
                        long level = Math.Max(1, DivideUp(keyBytes, (SlottedPage.BodySize - 32) / 2));
                        pages = level;
                        while (level > 1) { level = DivideUp(level, 3); pages += level; height++; }
                    }
                    replacementPages += pages;
                    roots++;
                    // Retained trees use their measured height, independent of row count.
                    touchesPerRow += 4L * height + 3;
                }
                long TargetKeyBytes(int ordinal)
                {
                    var column = item.Shape.Columns[ordinal];
                    // A change away from JSONB converts the stored text. The old index's
                    // measured geometry still supplies the delta subtracted by its caller.
                    var widths = column.Type.Type != DatabaseType.JsonBinary &&
                        item.Previous?.FindColumn(column.Name)?.Type.Type == DatabaseType.JsonBinary ? columnBytes : keyColumnBytes;
                    return JointColumnBytes(item, ordinal, widths, nonNullRows, rows, key: true);
                }

                maximumChunkTouches = Math.Max(maximumChunkTouches, Math.Min(64, rows) * touchesPerRow);
                totalTouches += rows * touchesPerRow;
                chunks += DivideUp(rows, 64) * (item.KeepsOwner ? built : 1) + (item.KeepsOwner ? built : 0);
            }
            foreach (var table in plan.Dropped)
            {
                oldPages += _database.DataStorage.GetOwnerPages(table.ObjectId).Count;
                foreach (var registration in registrations.Where(value => value.ObjectId == table.ObjectId))
                {
                    ulong pageOwner = _database.IndexManager.PageOwner(registration);
                    oldPages += CountJointIndexPages(registration.RootPageId, pageOwner, token,
                        retiredHeaps.Contains(pageOwner) ? registeredHeapPages : null).Pages;
                }
            }
            // The index directory includes dropped trees with no root registration.
            // Visit only retiring owners, and count registered trees once via their walk.
            long strandedPages = 0, strandedWal = 0;
            if (retiredHeaps.Count != 0)
            {
                var cleared = new byte[Page.Size];
                var zero = new byte[Page.Size];
                foreach (ulong owner in retiredHeaps)
                {
                    foreach (var page in _database.DataStorage.GetOwnerIndexPages(owner))
                    {
                        token.ThrowIfCancellationRequested();
                        if (registeredHeapPages.Contains((long)page)) { continue; }
                        using var handle = _database.DataStorage.PageManager.GetPage(page);
                        if (handle.Page.Type == PageType.Index && handle.Page.OwnerId == owner)
                        {
                            strandedPages++;
                            strandedWal += JointStrandedPageWal(handle.Page, cleared, zero);
                        }
                    }
                }
            }
            _jointMinimumReclamationBytes = Math.Max(oldPages * (Page.Size + 46) + strandedWal,
                replacementPages * (Page.Size + 46));
            oldPages += strandedPages;
            ConfigureJointEngineReserve(plan, intent, Math.Max(oldPages, replacementPages), replacementPages != 0);
            long replacement = Math.Max(0, replacementPages - _database.DataStorage.PageManager.FreePageCount) * Page.Size;
            JointSpaceReplacementBytes = replacement;
            // RegisterTouch may log a full pre-image (including spill); commit logs
            // a delta/committed image. Each payload <= B+8; each frame is 38 bytes.
            // CheckpointReplacementCopy truncates at chunk boundaries. Only a final
            // chunk or the root-creation bracket can overshoot the admitted threshold.
            long pageFrames = 2 * (Page.Size + 8 + 38);
            long allJournal = (totalTouches + roots) * pageFrames + chunks * 4 * 38;
            long overshoot = Math.Max(maximumChunkTouches, roots) * pageFrames + 4 * 38;
            JointSpaceDiscardBytes = JointEngineReserve(replacementPages);
            JointSpacePublicationBytes = JointPublicationBound(plan, intent);
            long Need(long threshold)
            {
                long journal = allJournal <= threshold ? allJournal : Math.Min(allJournal, threshold + overshoot);
                long subtotal = replacement + journal;
                return subtotal + DivideUp(subtotal, 4) + JointSpacePublicationBytes + JointSpaceDiscardBytes;
            }
            JointCopyCheckpointThreshold = JointCopyCheckpointBytes;
            long preferred = _database.Engine.EngineOptions.CheckpointJournalSize;
            long availableNow = _database.Engine.GetAvailableMigrationBytes(_database.Name);
            // A whole budget available now also permits newly added space. Otherwise
            // N is compared at its original pre-intent boundary; the live remainder
            // check below protects against other writers and sparse pending growth.
            long availableAtBoundary = Math.Max(availableBeforeIntent ?? availableNow, availableNow);
            // Kept heaps need only tree copies. Buy fewer forced flushes with the
            // engine's journal budget when admission can afford it; a small volume
            // retains the bounded 16 MiB route instead of refusing this optimization.
            if (plan.Tables.All(item => item.KeepsOwner || item.Previous is null) && preferred > JointCopyCheckpointBytes &&
                JointSpaceFloor(intent) + Need(preferred) <= availableAtBoundary && Need(preferred) <= availableNow)
            { JointCopyCheckpointThreshold = preferred; }
            // F separately pays for saving kind 9. V pays for publication and E
            // for discard/reclamation: none of those later phase budgets is spent
            // a second time by intent preparation. The reported boundary follows
            // object reservations and precedes the intent bracket.
            long intentBytes = JointSpaceFloor(intent);
            JointSpaceNeed = intentBytes + (plan.Tables.Length == 0 && plan.Dropped.Length == 0
                ? intentBytes : Need(JointCopyCheckpointThreshold));
            if (plan.Tables.Length == 0 && plan.Dropped.Length == 0)
            { JointSpaceDiscardBytes = intentBytes; JointSpacePublicationBytes = 0; }
            JointSpaceIndexPages = actualIndexPages;
            CheckJointSpace(JointSpaceNeed, availableAtBoundary);
            if (availableBeforeIntent is not null) { CheckJointSpace(JointSpaceNeed - intentBytes); }
        }
    }

    internal static long JointBracketBytes(long touches, long allocations)
        => checked(allocations * Page.Size + touches * 2 * (Page.Size + 46) + 152);

    internal static int JointTreeGrowth(int inserts, int entryBytes)
    {
        int capacity = (SlottedPage.BodySize - 32) / entryBytes;
        int children = Math.Max(3, (capacity - 1) / 2);
        int growth = 1; // An already full root can split on the first insert.
        // A grown root has one separator. Growing it again consumes its remaining
        // separator slots, then at least `children` new separators per level.
        for (int events = inserts; events >= capacity - 1; events = (events - (capacity - 1)) / children) { growth++; }
        return growth;
    }

    internal static int JointTreeHeight(global::Assimalign.Cohesion.Database.Storage.Storage storage, long root, ulong owner, out int rootFree)
    {
        rootFree = 0;
        for (int height = 1; height <= 64; height++)
        {
            if (root <= 0 || root >= storage.PageManager.PageCount)
            { throw new StorageCorruptionException((PageId)root, ErrorMessages.JointIndexShapeInvalid); }
            using var handle = storage.PageManager.GetPage((PageId)root);
            var body = handle.Page.AsBodySpan();
            if (handle.Page.Type != PageType.Index || handle.Page.OwnerId != owner ||
                BinaryPrimitives.ReadUInt16LittleEndian(body) != 0x5442 || body[2] != BTreeIndexManager.FormatVersion || body[3] is not (1 or 2))
            { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
            if (height == 1)
            {
                rootFree = BinaryPrimitives.ReadUInt16LittleEndian(body[6..]) - 32 - 2 * BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
                if (rootFree < 0 || rootFree > body.Length - 32)
                { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
            }
            if (body[3] == 1) { return height; }
            root = BinaryPrimitives.ReadInt64LittleEndian(body[24..]);
        }
        throw new StorageCorruptionException((PageId)root, ErrorMessages.JointIndexShapeInvalid);
    }

    private static long DivideUp(long value, long divisor) => checked(value / divisor + (value % divisor == 0 ? 0 : 1));

    // Engine headroom, not a prediction of individual reclamation writes. A
    // checkpoint-disabled engine needs the whole owner's WAL. Otherwise allow a
    // single in-flight reclamation bracket beyond the threshold: RunBatch
    // checks before EVERY owner's bracket, independently of worker cadence.
    // Include both page images and bracket frames in that overshoot. Dirty
    // pools need extra disk blocks only on strategies with sparse data growth.
    private void ConfigureJointEngineReserve(SqlJointMigrationPlan plan, SqlCatalogPendingMigration intent, long minimumPages, bool allocatesPages)
    {
        checked
        {
            _jointMinimumPages = minimumPages;
            var retiredHeaps = plan.Tables.Where(table => table.Previous is not null && !table.KeepsOwner)
                .Select(table => table.Previous!.ObjectId).Concat(plan.Dropped.Select(table => table.ObjectId)).ToHashSet();
            long retiredTrees = _database.IndexManager.ExportRegistrations().Where(registration =>
                _database.IndexManager.PageOwner(registration) != registration.ObjectId && (retiredHeaps.Contains(registration.ObjectId) ||
                plan.Tables.Any(table => table.KeepsOwner && table.Previous!.ObjectId == registration.ObjectId &&
                    !table.Indexes.Any(index => index.Name.Equals(registration.Definition.Name, StringComparison.OrdinalIgnoreCase) &&
                        SqlPlanExecutor.SameJointIndex(index, _catalog.GetIndexes(registration.ObjectId))))))
                .Select(_database.IndexManager.PageOwner).Distinct().LongCount();
            _jointReclamationOwners = Math.Max(plan.Tables.Count(table => !table.KeepsOwner) +
                plan.Tables.Sum(table => table.Indexes.Count(index => !table.KeepsOwner ||
                    !SqlPlanExecutor.SameJointIndex(index, _catalog.GetIndexes(table.Previous!.ObjectId)))),
                retiredHeaps.Count + retiredTrees);
            long overshoot = JointBracketBytes(SqlTableReclamation.BatchSize, 0);
            long threshold = _database.Engine.EngineOptions.CheckpointJournalSize;
            _jointReclamationLimit = threshold == 0 ? long.MaxValue : threshold + overshoot;
            long dirtyPools = allocatesPages && _database.Engine.SparseDataGrowth(_database.Name)
                ? _database.Engine.EngineOptions.BufferPoolCapacity + SqlDatabaseEngine.CatalogBufferPoolPages * Page.Size : 0;
            _jointReserveBase = JointSpaceFloor(intent) + dirtyPools;
        }
    }

    private long JointEngineReserve(long preparedPages)
    {
        checked
        {
            long pages = Math.Max(_jointMinimumPages, preparedPages);
            long whole = Math.Max(_jointMinimumReclamationBytes, preparedPages * (Page.Size + 46)) +
                (DivideUp(pages, SqlTableReclamation.BatchSize) + _jointReclamationOwners) * 152;
            long components = _jointReserveBase + Math.Min(whole, _jointReclamationLimit);
            return components + Math.Max(1024 * 1024, DivideUp(components, 4));
        }
    }

    // Each catalog record/chunk can grow one page and touch its old and new
    // page. Include old kind-6/kind-9 chunks and dependent descriptions; the
    // declaration supplies the new kind-6 chunks. No stored rows are examined.
    private long JointPublicationBound(SqlJointMigrationPlan plan, SqlCatalogPendingMigration intent)
    {
        long chunks = DivideUp(Encoding.UTF8.GetByteCount(intent.CanonicalDocument), 3 * 1024) +
            DivideUp(Encoding.UTF8.GetByteCount(_catalog.SchemaState?.CanonicalDocument ?? string.Empty), 3 * 1024);
        var image = _catalog.CaptureSnapshot();
        var retiring = plan.Tables.Where(table => table.Previous is not null).Select(table => table.Previous!).Concat(plan.Dropped).ToArray();
        // One bounded kind-20 history chunk is inserted or replaced with kind 6.
        // Count a kind-22 registration alongside every new and retired index description.
        long records = 9 + 3L * plan.Tables.Length + retiring.Length + 3L * plan.Tables.Sum(table => table.Indexes.Length) +
            2L * retiring.Sum(table => (long)image.GetIndexes(table.ObjectId).Count) +
            4L * plan.Tables.Sum(table => table.Shape.Columns.Count(column => column.Identity is not null)) +
            4L * retiring.Sum(table => table.Columns.Count(column => column.Identity is not null)) +
            2L * image.Views.Count(view => view.TableDependencies.Any(id => retiring.Any(table => table.ObjectId == id)));
        return checked(JointSpaceFloor(intent) + (chunks + records) * (5 * Page.Size + 168));
    }

    private static long JointColumnBytes(SqlJointMigrationTable item, int ordinal, long[] measured, long[] nonNullRows, long rows, bool key = false)
    {
        var column = item.Shape.Columns[ordinal];
        var old = item.Previous?.FindColumn(column.Name);
        if (old is null)
        {
            if (item.Values[ordinal] is SqlBoundConstant constant)
            {
                var writer = new DatabaseKeyWriter();
                if (key) { SqlRowCodec.AppendKeyValue(writer, column.Type.Type, constant.Value, column.Collation ?? Collation.Binary); }
                else { SqlRowCodec.AppendValue(writer, column.Type.Type, constant.Value); }
                return rows * writer.ToArray().Length;
            }
            int width = key && column.Type.Type == DatabaseType.JsonBinary ? BTreeIndex.MaxKeyLength :
                column.Type.Type == DatabaseType.Decimal ? 33 : SqlRowCodec.FixedColumnWidth(column.Type.Type);
            return checked(rows * (item.Values[ordinal] is null ? 1 : Math.Max(1, width)));
        }
        int oldOrdinal = item.Previous!.Columns.ToList().IndexOf(old);
        long actual = measured[oldOrdinal];
        long nonNull = nonNullRows[oldOrdinal], nulls = rows - nonNull;
        if (item.Values[ordinal] is not SqlBoundCast conversion) { return actual; }
        // A compact exponent or a change of type can widen an index key. The key
        // limit bounds every row whose insertion can succeed, including user casts.
        if (key && column.Type.Type == DatabaseType.JsonBinary && old.Type.Type != DatabaseType.JsonBinary)
        { return checked(nulls + nonNull * BTreeIndex.MaxKeyLength); }
        if (old.Type.Type == DatabaseType.Array) { throw new SqlPlanningException("CK00001", ErrorMessages.ArrayUnsupported); }
        if (conversion.Casts[(int)old.Type.Type] is { } cast && !SqlStandardCasts.Contains(cast))
        {
            // NULL never invokes a cast. Opaque output stays 1x, with the known
            // minimum CHAR padding included for potentially non-NULL results.
            return column.Type.Type == DatabaseType.Character && !key
                ? Math.Max(actual, checked(nulls + nonNull * ((column.Type.MaxLength ?? 1) + 4L))) : actual;
        }
        if (column.Type.Type == DatabaseType.Character)
        {
            long width = column.Type.MaxLength ?? 1;
            long padding = Math.Max(0, width -
                (old.Type.Type == DatabaseType.Character ? old.Type.MaxLength ?? 1 : 0));
            if (old.Type.Type is DatabaseType.String or DatabaseType.Character)
            { return key ? actual : checked(actual + nonNull * padding); }
            int rendered = RenderedWidth(old.Type.Type);
            if (rendered != 0 || old.Type.Type == DatabaseType.Binary)
            {
                // Successful built-in scalar/hex output is ASCII and pads to n;
                // longer non-space output refuses assignment before any write.
                long length = key && rendered != 0 ? Math.Min(width, rendered) : width;
                return checked(nulls + nonNull * (length + 4));
            }
            return key ? actual : Math.Max(actual, checked(nulls + nonNull * (width + 4)));
        }
        if (old.Type.Type == DatabaseType.JsonBinary && column.Type.Type is DatabaseType.String or DatabaseType.Json)
        { return checked(actual + nonNull); }
        if (column.Type.Type == DatabaseType.String)
        {
            int rendered = RenderedWidth(old.Type.Type);
            if (old.Type.Type == DatabaseType.Binary) { return checked(nulls + 2 * (actual - nulls) + 4 * nonNull); }
            return rendered == 0 ? actual : checked(nulls + nonNull * (rendered + 4));
        }
        int fixedWidth = column.Type.Type == DatabaseType.Decimal ? 33 : SqlRowCodec.FixedColumnWidth(column.Type.Type);
        return fixedWidth == 0 ? actual : checked(nulls + nonNull * fixedWidth);
    }

    private static int RenderedWidth(DatabaseType type) => type switch
    {
        DatabaseType.Boolean => 5, DatabaseType.Int8 => 4, DatabaseType.Int16 => 6,
        DatabaseType.Int32 => 11, DatabaseType.Int64 => 20, DatabaseType.Decimal => 31,
        DatabaseType.Float32 => 16, DatabaseType.Float64 => 25, DatabaseType.Date => 10,
        DatabaseType.Time => 16, DatabaseType.DateTime => 27, DatabaseType.DateTimeOffset => 33,
        DatabaseType.TimeSpan => 32, DatabaseType.Guid => 36, _ => 0,
    };

    // Walk self-delimiting component lengths, without materializing values. The
    // public reader validates each component; a local length walk avoids widening
    // its API just for this consumer. Row strings always use binary collation.
    private static void CountJointColumnBytes(ReadOnlySpan<byte> record, SqlCatalogTable table, long[] totals, long[] keyTotals, int[] missingWidths, long[] nonNullRows, int[]? jsonbKeyWidths)
    {
        int offset = SqlRowCodec.StampHeaderSize + 9, physical = 0;
        if (offset > record.Length) { throw new DatabaseTypeException(ErrorMessages.JointIndexShapeInvalid); }
        for (int column = 0; column < table.Columns.Count; column++)
        {
            int target = table.GetPhysicalOrdinal(column);
            while (physical < target && offset < record.Length)
            { offset += SqlRowCodec.ComponentLength(record[offset..]); physical++; }
            if (offset == record.Length)
            {
                totals[column] += missingWidths[column];
                keyTotals[column] += jsonbKeyWidths is not null && jsonbKeyWidths[column] != 0
                    ? jsonbKeyWidths[column] : missingWidths[column];
                if (missingWidths[column] > 1) { nonNullRows[column]++; }
                continue;
            }
            int length = SqlRowCodec.ComponentLength(record[offset..]);
            totals[column] += length;
            if (record[offset] != (byte)DatabaseType.Null) { nonNullRows[column]++; }
            int keyLength = length;
            if (table.Columns[column].Type.Type == DatabaseType.Character && length >= 4)
            {
                // CHAR key identity strips ASCII padding; row bytes retain it.
                while (keyLength > 4 && record[offset + keyLength - 3] == (byte)' ') { keyLength--; }
            }
            else if (jsonbKeyWidths is not null && jsonbKeyWidths[column] != 0 && length > 1)
            {
                var reader = new DatabaseKeyReader(record.Slice(offset, length));
                try
                {
                    byte[] key = SqlJsonbValue.FromCanonical(reader.ReadBinary()).Key;
                    // Binary component tag, zero escapes and two-byte terminator.
                    keyLength = key.Length + key.AsSpan().Count((byte)0) + 3;
                }
                catch (JsonException failure) { throw new DatabaseTypeException(ErrorMessages.JointIndexShapeInvalid, failure); }
            }
            keyTotals[column] += keyLength;
            offset += length;
            physical++;
        }
    }

    // Storage's public owner snapshots contain only heap pages. Walk registered trees
    // locally on the worker rather than adding a public Storage bridge. B-tree format 3:
    // BTreeNode.cs documents the 32-byte header, directory, tiebreakers and child slots.
    // Work/retention is O(index pages), independent of all other owners. No row decode.
    private (long Pages, int Height, long Bytes) CountJointIndexPages(long root, ulong owner, CancellationToken token, HashSet<long>? registered = null)
    {
        var pending = new Stack<(long Page, int Depth)>();
        var seen = new HashSet<long>();
        pending.Push((root, 1));
        int height = 0;
        long leafBytes = 0;
        while (pending.TryPop(out var next))
        {
            token.ThrowIfCancellationRequested();
            if (next.Page <= 0 || next.Page >= _database.DataStorage.PageManager.PageCount || !seen.Add(next.Page))
            { throw new StorageCorruptionException((PageId)next.Page, ErrorMessages.JointIndexShapeInvalid); }
            registered?.Add(next.Page);
            using var handle = _database.DataStorage.PageManager.GetPage((PageId)next.Page);
            var body = handle.Page.AsBodySpan();
            if (handle.Page.Type != PageType.Index || handle.Page.OwnerId != owner ||
                BinaryPrimitives.ReadUInt16LittleEndian(body) != 0x5442 || body[2] != BTreeIndexManager.FormatVersion || body[3] is not (1 or 2))
            { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
            height = Math.Max(height, next.Depth);
            int count = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
            if (32 + 2 * count > body.Length) { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
            if (body[3] == 1)
            {
                // Pruning only shifts/clears the directory; its orphaned payload stays
                // until insertion/compaction. Table X excludes those rebuilds. Measure
                // the stable high-water payload, conservatively including that garbage,
                // instead of racing a shifted directory while reading key lengths.
                int start = BinaryPrimitives.ReadUInt16LittleEndian(body[6..]);
                if (start < 32 + 2 * count || start > body.Length)
                { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
                leafBytes += body.Length - start + 2 * count;
                continue;
            }
            if (body[3] == 2) { pending.Push((BinaryPrimitives.ReadInt64LittleEndian(body[24..]), next.Depth + 1)); }
            for (int i = 0; i < count; i++)
            {
                int offset = BinaryPrimitives.ReadUInt16LittleEndian(body[(32 + 2 * i)..]);
                if (offset < 32 + 2 * count || offset > body.Length - 2)
                { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
                int header = BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]);
                int tie = header >> 14, key = header & 0x3fff;
                int child = offset + 2 + key + tie * 8;
                if (tie > 2 || key > 1024 || child > body.Length - 8)
                { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
                pending.Push((BinaryPrimitives.ReadInt64LittleEndian(body[child..]), next.Depth + 1));
            }
        }
        return (seen.Count, height, leafBytes);
    }

    // A stranded tree is immutable: no registration can supply it to a writer or
    // pruner. FreeOwnerPages clears the body, retypes the page, clears its owner,
    // and initializes its slotted header. Measure both WAL encodings exactly:
    // optional full pre-image + delta/committed image + 8-byte base + two frames.
    // PageImageCodec's length-only walk masks bytes 8..19, uses 32-byte blocks,
    // 4-byte run headers, and replaces deltas > B/2 when image <= delta+64.
    private static unsafe long JointStrandedPageWal(Page page, Span<byte> cleared, ReadOnlySpan<byte> zero)
    {
        var before = new ReadOnlySpan<byte>(page.Pointer, Page.Size);
        before[..Page.HeaderSize].CopyTo(cleared);
        cleared[Page.HeaderSize..].Clear();
        fixed (byte* pointer = cleared)
        {
            var after = new Page(pointer);
            after.Type = PageType.Reclaimed; after.OwnerId = 0;
            new SlottedPage(after).Initialize();
        }
        int image = JointRunBytes(zero, before);
        int delta = JointRunBytes(before, cleared);
        if (delta > Page.Size / 2)
        {
            int committed = JointRunBytes(zero, cleared);
            if (committed <= delta + 64) { delta = committed; }
        }
        return image + delta + 8L + 2 * 38;
    }

    private static int JointRunBytes(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        static int Segment(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        {
            int first = left.CommonPrefixLength(right);
            if (first == left.Length) { return 0; }
            int end = left.Length;
            while (left[end - 1] == right[end - 1]) { end--; }
            return 4 + end - first;
        }
        int bytes = Segment(before[..8], after[..8]) + Segment(before[20..32], after[20..32]);
        int position = 32;
        while (position < Page.Size)
        {
            position += before[position..].CommonPrefixLength(after[position..]);
            if (position == Page.Size) { break; }
            int start = position;
            int end = (start / 32 + 1) * 32;
            while (end < Page.Size && !before.Slice(end, 32).SequenceEqual(after.Slice(end, 32))) { end += 32; }
            position = end;
            while (before[end - 1] == after[end - 1]) { end--; }
            bytes += 4 + end - start;
        }
        return bytes;
    }
}
