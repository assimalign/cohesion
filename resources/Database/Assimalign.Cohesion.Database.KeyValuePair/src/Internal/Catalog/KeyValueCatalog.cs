using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.KeyValuePair.Catalog;
using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Stores the entry-space format marker and primary index registrations on Data pages in
/// the database's reserved catalog record space.
/// </summary>
/// <remarks>
/// Each mutation commits independently. Readers capture the published metadata while a
/// writer waits for admission or confirmation. A successful mutation publishes its new
/// value and location together after the database's durability policy has been applied.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("KeyValueCatalog")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueCatalog.DebugView))]
internal sealed class KeyValueCatalog
{
    internal const ulong CatalogOwner = KeyValueStorage.CatalogOwner;

    private const int indexRegistrationsKind = 1;
    private const int entrySpaceFormatKind = 2;

    private readonly KeyValueStorage _storage;
    // Bootstrap and close serialize the two record writers. Readers, checkpoints and
    // statement holders never acquire this permit. The monitor protects publication
    // only and is never held across admission, physical writes or durability waits.
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly object _sync = new();
    private int _entrySpaceFormatVersion = 1;
    private (PageId PageId, int SlotIndex)? _registrationsLocation;
    private (PageId PageId, int SlotIndex)? _formatLocation;
    private IReadOnlyList<BTreeIndexRegistration> _registrations = Array.Empty<BTreeIndexRegistration>();

    internal bool HasFormatMarker { get { lock (_sync) { return _formatLocation.HasValue; } } }
    internal bool HasRegistrationRecord { get { lock (_sync) { return _registrationsLocation.HasValue; } } }

    private KeyValueCatalog(KeyValueStorage storage)
    {
        _storage = storage;
    }

    /// <summary>
    /// Gets the data file set's entry-space format marker. Format 5 covers the entry
    /// records, primary tree and database totals. An absent marker reads as 1.
    /// A registered primary tree requires the engine's current version at open.
    /// </summary>
    public int EntrySpaceFormatVersion
    {
        get
        {
            lock (_sync)
            {
                return _entrySpaceFormatVersion;
            }
        }
    }

    /// <summary>
    /// Opens the catalog persisted on the given storage, loading any existing metadata records.
    /// </summary>
    /// <param name="storage">The database storage.</param>
    /// <returns>The catalog.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="storage"/> is null.</exception>
    /// <exception cref="KeyValueCatalogException">Thrown when a persisted record is malformed.</exception>
    internal static KeyValueCatalog Open(KeyValueStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        var catalog = new KeyValueCatalog(storage);
        catalog.Load();
        return catalog;
    }

    /// <summary>
    /// Captures the entry-space format and index registrations atomically.
    /// </summary>
    /// <returns>A read-only capture unaffected by later catalog writes.</returns>
    public KeyValueCatalogSnapshot CaptureSnapshot()
    {
        lock (_sync)
        {
            return new KeyValueCatalogSnapshot(_entrySpaceFormatVersion, Array.AsReadOnly(_registrations.ToArray()));
        }
    }

    /// <summary>
    /// Persists the entry-space format version. Self-committing, like every catalog write; called
    /// by the engine at database creation, before it registers the primary index (the space is
    /// born on the current format).
    /// </summary>
    /// <param name="version">The format version to persist.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version"/> is zero or negative.</exception>
    /// <exception cref="TransactionAdmissionCanceledException">The wait for journal admission was canceled.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the write.</exception>
    /// <exception cref="StorageException">The catalog write failed.</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">The commit was appended but could not be confirmed.</exception>
    public ValueTask SetEntrySpaceFormatVersionAsync(int version, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] record = new DatabaseKeyWriter().AppendInt32(entrySpaceFormatKind).AppendInt32(version).ToArray();
        _writer.Wait(cancellationToken);
        try
        {
            var location = CommitRecord(_storage, _formatLocation, record, cancellationToken);
            lock (_sync)
            {
                _formatLocation = location;
                _entrySpaceFormatVersion = version;
            }
            return default;
        }
        finally { _writer.Release(); }
    }

    /// <summary>
    /// Persists the physical index registrations exported by the index manager, so the primary
    /// key index re-attaches when the database reopens.
    /// </summary>
    /// <param name="registrations">The registrations to persist (replaces the stored set).</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="registrations"/> is null.</exception>
    /// <exception cref="ArgumentException">An index owner is outside the tree allocator's range.</exception>
    /// <exception cref="TransactionAdmissionCanceledException">The wait for journal admission was canceled.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the write.</exception>
    /// <exception cref="StorageException">The catalog write failed.</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">The commit was appended but could not be confirmed.</exception>
    public ValueTask SaveIndexRegistrationsAsync(IReadOnlyList<BTreeIndexRegistration> registrations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        cancellationToken.ThrowIfCancellationRequested();

        var snapshot = Array.AsReadOnly(registrations.ToArray());
        byte[] record = EncodeRegistrations(snapshot);
        _writer.Wait(cancellationToken);
        try
        {
            var location = CommitRecord(_storage, _registrationsLocation, record, cancellationToken);
            lock (_sync)
            {
                _registrationsLocation = location;
                _registrations = snapshot;
            }
            return default;
        }
        finally { _writer.Release(); }
    }

    /// <summary>
    /// Loads the persisted index registrations.
    /// </summary>
    /// <returns>The stored registrations, empty when none were saved.</returns>
    public IReadOnlyList<BTreeIndexRegistration> GetIndexRegistrations()
    {
        lock (_sync)
        {
            return _registrations;
        }
    }

    // Called during attach, before the engine publishes the loaded registrations.
    internal StorageCorruptionException InvalidRegistration()
    {
        var location = _registrationsLocation!.Value;
        return new StorageCorruptionException(location.PageId, location.SlotIndex, ErrorMessages.PrimaryIndexRegistrationInvalid);
    }

    // ── Persistence ────────────────────────────────────────────────────

    // Only the catalog owns these raw brackets. No logical writer is adopted.
    internal static (PageId PageId, int SlotIndex) CommitRecord(KeyValueStorage storage,
        (PageId PageId, int SlotIndex)? location, ReadOnlySpan<byte> payload, CancellationToken cancellationToken)
    {
        const string operation = "KeyValuePairCatalog";
        long commitLsn = 0;
        try
        {
            using (TransactionCheckpointInterlock.ForStorage(storage).Enter(operation, cancellationToken: cancellationToken))
            {
                using var transaction = storage.BeginTransaction(operation);
                location = storage.WriteCatalogRecord(transaction, location, payload);
                transaction.Commit(awaitDurability: false);
                // Sample before lease release can run a checkpoint. A later LSN
                // covers this commit because journal records flush in order.
                commitLsn = storage.WriteAheadJournal.LastLsn;
            }
            storage.EnsureCommitDurable(commitLsn);
            return location.Value;
        }
        catch (Exception failure) when (commitLsn != 0)
        {
            // Only recovery can determine which location survived a failed confirmation.
            storage.TakeOffline(StorageOfflineCause.WriteAheadFlushFailures, nameof(storage.EnsureCommitDurable), failure);
            throw DatabaseTransactionCommitUnconfirmedException.Create("CV06102", storage.Name, storage.OfflineError!);
        }
    }

    private void Load()
    {
        using var iterator = _storage.GetUnitIterator(CatalogOwner);

        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            try
            {
                var record = unit.Data.Span;
                if (record.Length < RecordVersionStamp.HeaderSize ||
                    record[..RecordVersionStamp.HeaderSize].ContainsAnyExcept((byte)0))
                {
                    throw new KeyValueCatalogException("CV06105", ErrorMessages.CatalogRecordStampInvalid);
                }
                var reader = new DatabaseKeyReader(record[RecordVersionStamp.HeaderSize..]);
                int kind = reader.ReadInt32();

                switch (kind)
                {
                    case indexRegistrationsKind when !_registrationsLocation.HasValue:
                        _registrations = DecodeRegistrations(ref reader);
                        _registrationsLocation = (unit.PageId, unit.SlotIndex);
                        break;

                    case entrySpaceFormatKind when !_formatLocation.HasValue:
                        _entrySpaceFormatVersion = reader.ReadInt32();
                        _formatLocation = (unit.PageId, unit.SlotIndex);
                        break;

                    case indexRegistrationsKind:
                    case entrySpaceFormatKind:
                        throw new KeyValueCatalogException("CV06105", string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogRecordDuplicate, kind));

                    default:
                        throw new KeyValueCatalogException("CV06105", string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyValueCatalogLoadKeyValueCatalog, kind));
                }
                if (!reader.IsAtEnd)
                {
                    throw new KeyValueCatalogException("CV06105", string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogRecordTrailingBytes, kind));
                }
            }
            catch (Exception error) when (error is KeyValueCatalogException or DatabaseTypeException
                or System.IO.InvalidDataException or FormatException or ArgumentException or OverflowException)
            {
                var corruption = new StorageCorruptionException(unit.PageId, unit.SlotIndex, error.Message, error);
                throw new KeyValueCatalogException("CV06105", corruption.Message, corruption);
            }
        }
    }

    private static byte[] EncodeRegistrations(IReadOnlyList<BTreeIndexRegistration> registrations)
    {
        var writer = new DatabaseKeyWriter();
        writer.AppendInt32(indexRegistrationsKind).AppendInt32(registrations.Count);

        foreach (var registration in registrations)
        {
            if (!IsTreeOwner(registration.ObjectId))
            {
                throw new ArgumentException(ErrorMessages.PrimaryIndexRegistrationInvalid, nameof(registrations));
            }
            writer.AppendInt64((long)registration.ObjectId)
                  .AppendString(registration.Definition.Name, Collation.Binary)
                  .AppendInt8((sbyte)registration.Definition.Kind)
                  .AppendBoolean(registration.Definition.IsUnique)
                  .AppendInt64(registration.RootPageId);
        }

        return writer.ToArray();
    }

    private static IReadOnlyList<BTreeIndexRegistration> DecodeRegistrations(ref DatabaseKeyReader reader)
    {
        int count = reader.ReadInt32();
        // The slot bounds the number of registrations. Never allocate from an unchecked count.
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var registrations = new List<BTreeIndexRegistration>();

        for (int i = 0; i < count; i++)
        {
            ulong objectId = unchecked((ulong)reader.ReadInt64());
            if (!IsTreeOwner(objectId))
            {
                throw new KeyValueCatalogException("CV06105", ErrorMessages.PrimaryIndexRegistrationInvalid);
            }
            string indexName = reader.ReadString(out _);
            var kind = (IndexKind)reader.ReadInt8();
            bool unique = reader.ReadBoolean();
            long rootPageId = reader.ReadInt64();

            registrations.Add(new BTreeIndexRegistration(
                objectId, new IndexDefinition(indexName, kind, unique), rootPageId));
        }

        return registrations.AsReadOnly();
    }

    private static bool IsTreeOwner(ulong owner)
        => owner > KeyValueStorage.KeySpaceOwner && owner <= long.MaxValue;

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueCatalog value)
        {
            _ = value;
        }
    }
}
