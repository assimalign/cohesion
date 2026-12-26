using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

/// <summary>
/// Executes key-value commands against the entry record space through the
/// primary key index — the model's <b>index-primary</b> composition: the B+Tree
/// is the key structure (key → packed entry location), the record space holds
/// the MVCC-stamped values, and every read seeks rather than scans (the inverse
/// of the SQL engine's scan-primary shape — deliberately, this is the kernel
/// generality exercise).
/// </summary>
/// <remarks>
/// <para>
/// <b>Reads</b> (get/exists/scan) take no locks: the primary index's cursor
/// filters entries through the command's snapshot, and each fetched record's
/// stamps are re-checked against the same snapshot (defense in depth — entries
/// mirror record stamps by the maintenance discipline, so a divergence is a bug
/// this filter contains rather than surfaces).
/// </para>
/// <para>
/// <b>Writes</b> (put, delete, and several of them in one command) execute in two
/// phases. Phase one — no physical bracket: acquire each key's exclusive lock
/// through the lock manager (<c>LockResource.Entry(keySpace, key.Hash())</c>, the
/// same identity the B+Tree's unique enforcement locks internally, so its in-gate
/// acquisition is a same-owner re-grant), then take the snapshot of the write
/// (<see cref="KeyValueStatementContext.AfterLocks"/>) and resolve the key's visible
/// version. A transaction that keeps its snapshot re-validates that version against its
/// <em>current</em> stamps — the latest-state check under the lock: a version tombstoned
/// by a concurrently committed transaction fails the command with the retryable
/// first-updater-wins conflict. Key-grain
/// locks are the model's <em>only</em> user-visible conflict surface: every
/// mutation is keyed by exactly one key, so the key lock subsumes the SQL engine's
/// separate per-row location locks (a genuine composition difference, recorded in
/// docs/DESIGN.md). Phase two — the coordinator's gated apply bracket: tombstone
/// the old version in place, insert the new one, mirror both in the primary
/// index, and record every effect in the version-store ledger so rollback can
/// undo it logically. Conditional misses (compare-and-swap) are decided under
/// the locks <em>before</em> the apply phase and return first-class not-applied
/// outcomes — no mutation, no exception.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("KeyValueOperationExecutor")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueOperationExecutor.DebugView))]
internal sealed class KeyValueOperationExecutor
{
    private static readonly string _errorExecutorEnsureLatestVersionFailure3 = ErrorMessages.ExecutorEnsureLatestVersionFailure3;

    private static readonly string _errorExecutorEnsureLatestVersionFailure = ErrorMessages.ExecutorEnsureLatestVersionFailure;

    private static readonly string _errorExecutorAcquireKeyLockAsyncFailure = ErrorMessages.ExecutorAcquireKeyLockAsyncFailure;

    private static readonly string _errorExecutorExecutePutAsyncFailure = ErrorMessages.ExecutorExecutePutAsyncFailure;

    // Test seam: after the last effect of a write command, while its statement apply is still admitted.
    internal static Action? AfterWritesApplied { get; set; }

    /// <summary>
    /// The object id of the (single, implicit) key space: the owner tag of the
    /// entry record chain, the object the primary index registers under, and the
    /// object component of every key lock.
    /// </summary>
    internal const ulong KeySpaceObjectId = KeyValueStorage.KeySpaceOwner;

    /// <summary>
    /// The primary key index's name in the index directory and the catalog's
    /// registrations.
    /// </summary>
    internal const string PrimaryIndexName = "key";


    private static readonly IReadOnlyList<DatabaseColumn> _entryColumns =
    [
        new DatabaseColumn { Name = "key", Ordinal = 0, Type = DatabaseType.Binary },
        new DatabaseColumn { Name = "value", Ordinal = 1, Type = DatabaseType.Binary },
        new DatabaseColumn { Name = "etag", Ordinal = 2, Type = DatabaseType.Int64 },
    ];

    private static readonly IReadOnlyList<DatabaseColumn> _putColumns =
    [
        new DatabaseColumn { Name = "applied", Ordinal = 0, Type = DatabaseType.Boolean },
        new DatabaseColumn { Name = "etag", Ordinal = 1, Type = DatabaseType.Int64, IsNullable = true },
    ];

    private static readonly IReadOnlyList<DatabaseColumn> _existsColumns =
    [
        new DatabaseColumn { Name = "exists", Ordinal = 0, Type = DatabaseType.Boolean },
    ];

    private static readonly IReadOnlyList<DatabaseColumn> _keySpaceColumns =
    [
        new DatabaseColumn { Name = "database_name", Ordinal = 0, Type = DatabaseType.String },
        new DatabaseColumn { Name = "keyspace_id", Ordinal = 1, Type = DatabaseType.Int64 },
        new DatabaseColumn { Name = "entry_space_format_version", Ordinal = 2, Type = DatabaseType.Int32 },
        new DatabaseColumn { Name = "primary_index_name", Ordinal = 3, Type = DatabaseType.String },
        new DatabaseColumn { Name = "index_kind", Ordinal = 4, Type = DatabaseType.String },
        new DatabaseColumn { Name = "is_unique", Ordinal = 5, Type = DatabaseType.Boolean },
    ];

    private static readonly IReadOnlyList<DatabaseColumn> _functionColumns =
    [
        new DatabaseColumn { Name = "name", Ordinal = 0, Type = DatabaseType.String },
        new DatabaseColumn { Name = "parameter_types", Ordinal = 1, Type = DatabaseType.Binary },
        new DatabaseColumn { Name = "return_type", Ordinal = 2, Type = DatabaseType.Int8 },
        new DatabaseColumn { Name = "called_on_null_input", Ordinal = 3, Type = DatabaseType.Boolean },
    ];

    private static readonly IReadOnlyList<DatabaseColumn> _statisticsColumns =
    [
        new DatabaseColumn { Name = "entry_count", Ordinal = 0, Type = DatabaseType.Int64 },
        new DatabaseColumn { Name = "approximate_bytes", Ordinal = 1, Type = DatabaseType.Int64 },
    ];

    private readonly KeyValueStatistics _statistics;
    private readonly DatabaseName _databaseName;
    private readonly KeyValueCatalog _catalog;
    private readonly KeyValueFunctionCatalog _functions;
    private readonly KeyValueStorage _storage;
    private readonly BTreeIndex _primaryIndex;
    private readonly BTreeRecordVersionIndex _primaryIndexVersions;

    internal KeyValueOperationExecutor(DatabaseName databaseName, KeyValueCatalog catalog, KeyValueStorage storage, BTreeIndex primaryIndex,
        KeyValueFunctionCatalog functions, KeyValueStatistics statistics)
    {
        _statistics = statistics;
        _databaseName = databaseName;
        _catalog = catalog;
        _functions = functions;
        _storage = storage;
        _primaryIndex = primaryIndex;
        _primaryIndexVersions = BTreeRecordVersionIndex.Create(primaryIndex);
    }

    /// <summary>
    /// Executes one key-value request under the given command context.
    /// </summary>
    internal async ValueTask<DatabaseResult> ExecuteAsync(KeyValueRequest request, KeyValueStatementContext context, CancellationToken cancellationToken)
    {
        return request switch
        {
            KeyValueKeySpacesRequest => ExecuteKeySpaces(cancellationToken),
            KeyValueFunctionsRequest => ExecuteFunctions(cancellationToken),
            KeyValueStatisticsRequest => ExecuteStatistics(context, cancellationToken),
            KeyValueFunctionRequest call => ExecuteFunction(call, cancellationToken),
            KeyValueGetRequest get => await ExecuteGetAsync(get, context, cancellationToken).ConfigureAwait(false),
            KeyValueExistsRequest exists => await ExecuteExistsAsync(exists, context, cancellationToken).ConfigureAwait(false),
            KeyValueScanRequest scan => await ExecuteScanAsync(scan, context, cancellationToken).ConfigureAwait(false),
            KeyValuePutRequest => await ExecuteWritesAsync([request], context, cancellationToken).ConfigureAwait(false),
            KeyValueDeleteRequest => new KeyValueResult(DatabaseResultStatus.Success,
                (await ExecuteWritesAsync([request], context, cancellationToken).ConfigureAwait(false)).AffectedCount),
            KeyValueWriteRequest write => await ExecuteWritesAsync(write.Writes, context, cancellationToken).ConfigureAwait(false),
            _ => throw DatabaseException.CreateKeyValuePairFailure("CV05002", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.OperationExecutorExecuteAsyncDatabase, request.GetType().Name)),
        };
    }

    private DatabaseResult ExecuteFunction(KeyValueFunctionRequest request, CancellationToken cancellationToken)
    {
        KeyValueFunction function = _functions.Resolve(request.Name, request.ArgumentValues);
        var arguments = new KeyValueArguments(request.ArgumentValues, new KeyValueFunctionContext(_databaseName, cancellationToken));
        object? value = function.Invoke(in arguments);
        IReadOnlyList<DatabaseColumn> columns =
        [
            new DatabaseColumn { Name = "value", Ordinal = 0, Type = function.ReturnType, IsNullable = true },
        ];
        return new KeyValueMaterializedResultSet(columns, [[value]]);
    }

    // ── Reads ──────────────────────────────────────────────────────────

    private DatabaseResult ExecuteStatistics(KeyValueStatementContext context, CancellationToken cancellationToken)
    {
        var committed = _statistics.Capture(context.Transaction, cancellationToken);
        var own = context.StatisticsDelta?.Value ?? default;
        return new KeyValueMaterializedResultSet(_statisticsColumns,
            [[committed.Entries + own.Entries, committed.Bytes + own.Bytes]]);
    }

    private DatabaseResult ExecuteFunctions(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rows = new List<object?[]>(_functions.Count);

        foreach (KeyValueFunction function in _functions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var signature = function.ParameterTypes;
            var parameterTypes = new byte[signature.Length];
            for (int index = 0; index < parameterTypes.Length; index++)
            {
                parameterTypes[index] = (byte)signature[index];
            }

            rows.Add([
                function.Name.ToString(), parameterTypes, (sbyte)function.ReturnType,
                function.NullBehavior == KeyValueNullBehavior.CalledOnNullInput,
            ]);
        }

        return new KeyValueMaterializedResultSet(_functionColumns, rows);
    }

    private DatabaseResult ExecuteKeySpaces(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var catalog = _catalog.CaptureSnapshot();
        var rows = new List<object?[]>();

        // Only the implicit key space is supported. Catalog registrations are
        // its source of identity and index metadata; physical pages stay private.
        foreach (var registration in catalog.IndexRegistrations)
        {
            if (registration.ObjectId != KeySpaceObjectId &&
                string.Equals(registration.Definition.Name, PrimaryIndexName, StringComparison.Ordinal))
            {
                rows.Add([
                    _databaseName.ToString(), (long)KeySpaceObjectId, catalog.EntrySpaceFormatVersion,
                    registration.Definition.Name, registration.Definition.Kind.ToString(), registration.Definition.IsUnique,
                ]);
            }
        }

        return new KeyValueMaterializedResultSet(_keySpaceColumns, rows);
    }

    private async ValueTask<DatabaseResult> ExecuteGetAsync(KeyValueGetRequest request, KeyValueStatementContext context, CancellationToken cancellationToken)
    {
        var rows = new List<object?[]>(1);
        var current = await ResolveCurrentAsync(request.Key, context, cancellationToken).ConfigureAwait(false);

        if (current is not null)
        {
            rows.Add([current.Value.Key, current.Value.Value, (long)current.Value.Writer.Value]);
        }

        return new KeyValueMaterializedResultSet(_entryColumns, rows);
    }

    private async ValueTask<DatabaseResult> ExecuteExistsAsync(KeyValueExistsRequest request, KeyValueStatementContext context, CancellationToken cancellationToken)
    {
        var current = await ResolveCurrentAsync(request.Key, context, cancellationToken).ConfigureAwait(false);

        return new KeyValueMaterializedResultSet(_existsColumns, [[current is not null]]);
    }

    private async ValueTask<DatabaseResult> ExecuteScanAsync(KeyValueScanRequest request, KeyValueStatementContext context, CancellationToken cancellationToken)
    {
        IndexKeyRange range = BuildScanRange(request);
        var rows = new List<object?[]>();
        int limit = request.Limit ?? int.MaxValue;

        if (limit > 0)
        {
            await using var cursor = _primaryIndex.OpenCursor(context.Snapshot, range, cancellationToken: cancellationToken);

            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                var version = ReadVisibleVersion(cursor.CurrentEntryReference, context.Snapshot);

                if (version is null)
                {
                    continue;
                }

                rows.Add([version.Value.Key, version.Value.Value, (long)version.Value.Writer.Value]);

                if (rows.Count >= limit)
                {
                    break;
                }
            }
        }

        return new KeyValueMaterializedResultSet(_entryColumns, rows);
    }

    // ── Writes ─────────────────────────────────────────────────────────

    /// <summary>
    /// Runs the puts and deletes of one command. They apply together, or none of them does: when
    /// one condition does not hold, and when one of them fails.
    /// </summary>
    /// <returns>One row for each write, in the order of the requests.</returns>
    private async ValueTask<KeyValueMaterializedResultSet> ExecuteWritesAsync(IReadOnlyList<KeyValueRequest> requests, KeyValueStatementContext context, CancellationToken cancellationToken)
    {
        KeyWrite[] writes = [.. requests.Select(request => new KeyWrite(request, new IndexKey(request is KeyValuePutRequest put ? put.Key : ((KeyValueDeleteRequest)request).Key)))];

        // Phase one: each key's exclusive lock — the model's single conflict
        // arbiter — acquired before the gate, per the lock-ordering rule. Every
        // command takes its locks in the same order, so two auto-committed ones
        // that share several keys wait for each other and never deadlock.
        IEnumerable<KeyWrite> ordered = writes.Length == 1 ? writes : writes.OrderBy(write => write.Key.Hash());
        foreach (KeyWrite write in ordered)
        {
            await AcquireKeyLockAsync(context, write.Key, cancellationToken).ConfigureAwait(false);
        }
        context = context.AfterLocks();

        // Conditional decisions happen under the locks, before any mutation: a
        // miss is a first-class not-applied outcome, never an exception.
        bool isApplied = true;
        for (int index = 0; index < writes.Length; index++)
        {
            var current = await ResolveCurrentAsync(writes[index].Key.Encoded, context, cancellationToken).ConfigureAwait(false);

            // Re-validate the visible version as latest under the lock: a set
            // deleter from another transaction is a concurrently committed
            // change that only a fixed snapshot cannot see — first-updater-wins.
            if (current is not null)
            {
                EnsureLatestVersion(current.Value.Location, context.Transaction.Sequence);
            }

            writes[index] = writes[index] with { Current = current };
            isApplied &= writes[index].IsConditionMet;
        }

        int changes = isApplied ? writes.Count(write => write.HasEffect) : 0;
        if (changes > 0)
        {
            await ApplyWritesAsync(writes, context, cancellationToken).ConfigureAwait(false);
        }

        return new KeyValueMaterializedResultSet(_putColumns, [.. writes.Select(write => new object?[]
        {
            isApplied,
            !isApplied ? (long?)write.Current?.Writer.Value : write.Request is KeyValuePutRequest ? (long)context.Transaction.Sequence.Value : null,
        })], changes);
    }

    /// <summary>
    /// Phase two: the changes of all writes in one bracket, with one update of the statistics.
    /// </summary>
    private async ValueTask ApplyWritesAsync(KeyWrite[] writes, KeyValueStatementContext context, CancellationToken cancellationToken)
    {
        await context.Coordinator.ApplyStatementAsync<bool>(context.Transaction, async bracket =>
        {
            long entries = 0;
            long bytes = 0;

            foreach (KeyWrite write in writes)
            {
                if (write.Current is { } current)
                {
                    TombstoneVersion(context, bracket, current.Location);
                    await TombstoneIndexEntryAsync(context, write.Key, current.Location, cancellationToken).ConfigureAwait(false);
                    entries--;
                    bytes -= current.Key.Length + current.Value.Length;
                }

                if (write.Request is KeyValuePutRequest put)
                {
                    await InsertVersionAsync(context, bracket, write.Key, put.Value, cancellationToken).ConfigureAwait(false);
                    entries++;
                    bytes += put.Key.Length + put.Value.Length;
                }
            }

            KeyValueStatisticsRecord.Add(_storage, bracket, entries, bytes);
            context.StatisticsDelta!.Add(context, entries, bytes);
            AfterWritesApplied?.Invoke();
            return true;
        }, durable: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Acquires the key's exclusive lock for the command's transaction, and gives the grant
    /// back when the transaction ended while the request waited.
    /// </summary>
    /// <remarks>
    /// The transaction can end on another thread while its command waits: a caller's
    /// rollback, the session closing, or a host rolling back a wire session's transaction.
    /// The end fails the requests it finds queued (<c>LockManager.ReleaseAll</c>), but a
    /// request queued just after that release is granted later, to a transaction that will
    /// never release it again, so every later writer of the key would wait forever. The
    /// kernel already refuses the command's bracket for an ended transaction; this check
    /// releases the late grant, as the Graph, Documents and Blob engines do for their writer
    /// lock. While the transaction manager still tracks the transaction (a rollback whose undo
    /// is deferred, #1226), the coordinator's lock manager leaves that release to the manager,
    /// which makes it once the undo completes; the end still failed the requests it found
    /// queued. A grant to a transaction that is still active is kept even when the command
    /// then fails: the transaction stays usable (a command is statement-atomic), and
    /// releasing all of its locks would expose the keys its earlier commands wrote.
    /// </remarks>
    /// <exception cref="TransactionAbortedException">The command's transaction ended while the request waited.</exception>
    private static async ValueTask AcquireKeyLockAsync(KeyValueStatementContext context, IndexKey indexKey, CancellationToken cancellationToken)
    {
        var owner = context.Transaction.Sequence;

        await context.Coordinator.LockManager.AcquireAsync(
            owner, LockResource.Entry(KeySpaceObjectId, indexKey.Hash()), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);

        // The kernel sets an ended transaction's state before it releases its locks, so a
        // grant made after that release always observes the end here.
        if (context.Transaction.State != TransactionState.Active)
        {
            context.Coordinator.LockManager.ReleaseAll(owner);
            throw new TransactionAbortedException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorExecutorAcquireKeyLockAsyncFailure, owner));
        }
    }

    // ── Version resolution and validation ──────────────────────────────

    /// <summary>
    /// Resolves the key's visible, live version through the command snapshot: an
    /// exact-key index seek, with each candidate's record stamps re-checked
    /// against the same snapshot and its decoded key compared to the requested
    /// key (an exact-range cursor cannot yield another key; the comparison is
    /// defense in depth against a corrupted entry reference).
    /// </summary>
    private async ValueTask<ResolvedVersion?> ResolveCurrentAsync(ReadOnlyMemory<byte> key, KeyValueStatementContext context, CancellationToken cancellationToken)
    {
        var indexKey = new IndexKey(key);
        var range = new IndexKeyRange(indexKey, indexKey, IsStartInclusive: true, IsEndInclusive: true);

        await using var cursor = _primaryIndex.OpenCursor(context.Snapshot, range, cancellationToken: cancellationToken);

        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            var version = ReadVisibleVersion(cursor.CurrentEntryReference, context.Snapshot);

            if (version is null || !version.Value.Key.AsSpan().SequenceEqual(key.Span))
            {
                continue;
            }

            return version;
        }

        return null;
    }

    /// <summary>
    /// Reads and decodes the record behind an index entry, returning it only when
    /// its stamps admit it through the snapshot (visible writer, no visible
    /// deleter). An entry whose record was reclaimed beneath it (a deleted or
    /// reverted slot, a freed or reallocated page) reads as absence; a page that
    /// fails its checksum or cannot be read fails the command (#1342).
    /// </summary>
    /// <remarks>
    /// Storage confirms each owned copy against every page mutation, including forward
    /// writes and rollback restores (#1365, #1372). A failed decode is damage in that stable
    /// record; no speculative confirming re-read or whole-transaction lock wait is needed.
    /// </remarks>
    /// <exception cref="StorageCorruptionException">
    /// The entry page failed its checksum or is malformed, or the record does not decode. The read
    /// checked the page's type and owner, so a record it returned is a key-space entry record, and
    /// one that does not decode is damaged, not reclaimed or reused: it fails the command instead
    /// of reading the key as missing (#1342, #1362), as the Graph, Documents and Blob codecs raise
    /// on a malformed record.
    /// </exception>
    private ResolvedVersion? ReadVisibleVersion(ulong entryReference, TransactionSnapshot snapshot)
    {
        var (pageId, slotIndex) = KeyValueRecordLocation.Unpack(entryReference);
        _storage.EntryReading?.Invoke();

        if (!_storage.TryReadRecord(pageId, slotIndex, KeySpaceObjectId, out var record))
        {
            return null;
        }

        byte[] key;
        byte[] value;
        TransactionSequence writer;
        TransactionSequence deleter;

        try
        {
            KeyValueRecordCodec.Decode(record.Span, out key, out value, out writer, out deleter);
        }
        catch (DatabaseTypeException defect)
        {
            throw new StorageCorruptionException(pageId, slotIndex, string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.StoredEntryDecodeFailed, defect.Message), defect);
        }

        bool visible = snapshot.IsVisible(writer)
            && (deleter == TransactionSequence.None || !snapshot.IsVisible(deleter));

        return visible ? new ResolvedVersion(key, value, writer, entryReference) : null;
    }

    /// <summary>
    /// The latest-state check under the exclusive key lock: a version tombstoned
    /// by a concurrently committed transaction fails the command with the
    /// retryable write-write conflict — first-updater-wins. (A snapshot
    /// visibility check alone would admit write skew; this is the B+Tree
    /// uniqueness-discipline precedent, the same check the SQL engine runs per
    /// target row.)
    /// </summary>
    /// <exception cref="TransactionAbortedException">The key was modified by a concurrently committed transaction.</exception>
    /// <exception cref="StorageCorruptionException">
    /// The version's page failed its checksum, or the version's live slot holds a record too short
    /// for its stamps: a damaged page or record is not a conflict to retry (#1342, #1362).
    /// </exception>
    private void EnsureLatestVersion(ulong entryReference, TransactionSequence self)
    {
        var (pageId, slotIndex) = KeyValueRecordLocation.Unpack(entryReference);

        if (!_storage.TryReadRecord(pageId, slotIndex, KeySpaceObjectId, out var record))
        {
            throw new TransactionAbortedException(
                _errorExecutorEnsureLatestVersionFailure);
        }

        if (record.Length < KeyValueRecordCodec.StampHeaderSize)
        {
            throw new StorageCorruptionException(
                pageId,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutorEnsureLatestVersionFailure2, slotIndex, (long)pageId, record.Length, KeyValueRecordCodec.StampHeaderSize));
        }

        var (_, deleter) = KeyValueRecordCodec.ReadStamps(record.Span);

        if (deleter != TransactionSequence.None && deleter != self)
        {
            throw new TransactionAbortedException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorExecutorEnsureLatestVersionFailure3, deleter));
        }
    }

    /// <summary>
    /// Stamps the record's deleter with the command's transaction sequence — the
    /// same-length in-place tombstone write — and records it in the version-store
    /// ledger for logical undo and pruning.
    /// </summary>
    private void TombstoneVersion(KeyValueStatementContext context, StorageTransaction bracket, ulong entryReference)
    {
        var (pageId, slotIndex) = KeyValueRecordLocation.Unpack(entryReference);
        var current = _storage.ReadEntry(pageId, slotIndex);
        byte[] tombstoned = KeyValueRecordCodec.WithDeleter(current.Span, context.Transaction.Sequence);
        _storage.UpdateEntry(bracket, pageId, slotIndex, tombstoned);
        context.Coordinator.VersionStore.RecordTombstoned(context.Transaction.Sequence, pageId, slotIndex);
    }

    /// <summary>
    /// Tombstones the version's primary-index entry with the command's
    /// transaction sequence (mirroring the record's deleter stamp) and records it
    /// in the ledger so a logical rollback restores it.
    /// </summary>
    private async ValueTask TombstoneIndexEntryAsync(KeyValueStatementContext context, IndexKey indexKey, ulong entryReference, CancellationToken cancellationToken)
    {
        await _primaryIndex.DeleteAsync(context.Transaction, indexKey, entryReference, cancellationToken).ConfigureAwait(false);
        context.Coordinator.VersionStore.RecordIndexEntryTombstoned(context.Transaction.Sequence, _primaryIndexVersions, indexKey.Encoded, entryReference);
    }

    /// <summary>
    /// Inserts the version that the command writes for a key: the record with its
    /// writer stamp and the entry for it in the primary index, each recorded in the
    /// ledger so a logical rollback removes it.
    /// </summary>
    /// <exception cref="TransactionAbortedException">
    /// The key has a live entry our snapshot cannot see: a concurrently committed
    /// writer beat this command to it. The bracket rolls back, and the conflict is retryable.
    /// </exception>
    private async ValueTask InsertVersionAsync(KeyValueStatementContext context, StorageTransaction bracket, IndexKey indexKey, ReadOnlyMemory<byte> value, CancellationToken cancellationToken)
    {
        byte[] record = KeyValueRecordCodec.Encode(indexKey.Encoded.Span, value.Span, context.Transaction.Sequence);
        var (pageId, slotIndex) = _storage.InsertEntry(bracket, KeySpaceObjectId, record);
        context.Coordinator.VersionStore.RecordCreated(context.Transaction.Sequence, pageId, slotIndex);

        ulong reference = KeyValueRecordLocation.Pack(pageId, slotIndex);

        try
        {
            await _primaryIndex.InsertAsync(context.Transaction, indexKey, reference, cancellationToken).ConfigureAwait(false);
        }
        catch (IndexUniqueViolationException exception)
        {
            throw new TransactionAbortedException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorExecutorExecutePutAsyncFailure, indexKey),
                exception);
        }

        context.Coordinator.VersionStore.RecordIndexEntryCreated(context.Transaction.Sequence, _primaryIndexVersions, indexKey.Encoded, reference);
    }

    /// <summary>
    /// Builds the index key range for a scan: an explicit [start, end) range, or
    /// a prefix mapped to [prefix, successor(prefix)) via byte-successor
    /// arithmetic (a prefix of all 0xFF bytes has no successor — the range is
    /// unbounded above).
    /// </summary>
    private static IndexKeyRange BuildScanRange(KeyValueScanRequest request)
    {
        if (request.Prefix is { } prefix)
        {
            IndexKey? end = Successor(prefix.Span) is { } successor ? new IndexKey(successor) : null;
            return new IndexKeyRange(new IndexKey(prefix), end, IsStartInclusive: true, IsEndInclusive: false);
        }

        IndexKey? start = request.Start is { } s ? new IndexKey(s) : null;
        IndexKey? endBound = request.End is { } e ? new IndexKey(e) : null;

        return new IndexKeyRange(start, endBound, IsStartInclusive: true, IsEndInclusive: false);
    }

    /// <summary>
    /// Computes the shortest key strictly greater than every key carrying the
    /// prefix: increment the last non-0xFF byte and truncate behind it. Null when
    /// no such key exists (the prefix is all 0xFF bytes).
    /// </summary>
    private static byte[]? Successor(ReadOnlySpan<byte> prefix)
    {
        for (int index = prefix.Length - 1; index >= 0; index--)
        {
            if (prefix[index] != 0xFF)
            {
                byte[] successor = prefix.Slice(0, index + 1).ToArray();
                successor[index]++;
                return successor;
            }
        }

        return null;
    }

    private readonly record struct ResolvedVersion(byte[] Key, byte[] Value, TransactionSequence Writer, ulong Location);

    /// <summary>
    /// One put or delete of a command, with the key's visible version once that is resolved.
    /// </summary>
    private readonly record struct KeyWrite(KeyValueRequest Request, IndexKey Key, ResolvedVersion? Current = null)
    {
        internal bool HasEffect => Request is KeyValuePutRequest || Current is not null;

        internal bool IsConditionMet => Request switch
        {
            KeyValuePutRequest { OnlyIfAbsent: true } => Current is null,
            KeyValuePutRequest { ExpectedETag: { } expected } => expected == (long?)Current?.Writer.Value,
            KeyValueDeleteRequest { ExpectedETag: { } expected } => expected == (long?)Current?.Writer.Value,
            _ => true,
        };
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueOperationExecutor value)
        {
            _ = value;
        }
    }
}
