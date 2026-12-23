using System;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Places encoded catalog records. The caller controls admission, the physical bracket,
/// durability and publication. No record operation starts or ends a bracket.
/// </summary>
[DebuggerDisplay("SqlCatalogStorage")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlCatalogStorage
{
    private readonly SqlStorage _storage;

    internal SqlCatalogStorage(SqlStorage storage) => _storage = storage;

    internal TransactionCheckpointInterlock Interlock => TransactionCheckpointInterlock.ForStorage(_storage);
    internal StorageOfflineException? OfflineError => _storage.OfflineError;
    internal bool IsOffline => _storage.IsOffline;
    internal long LastLsn => _storage.WriteAheadJournal.LastLsn;

    internal StorageUnitIterator GetUnitIterator() => _storage.GetUnitIterator();

    internal StorageTransaction BeginTransaction(string bracketClass, long owner = 0)
        => _storage.BeginTransaction(bracketClass, owner);

    // A split commit still needs the durable bracket's pre-append capability
    // check. Commit(false) by itself permits an append on a volatile journal.
    internal void EnsureConfirmable(StorageTransaction transaction)
    {
        var policy = _storage.CommitDurability;
        if (policy != StorageCommitDurability.None && !_storage.Journal.SupportsDurableFlush)
        {
            throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.CatalogCommitNotSupported, transaction.Sequence, policy));
        }
    }

    internal void ConfirmDdlCommit(long lsn) => _storage.ConfirmDdlCommit(lsn);

    internal void TakeOffline(StorageOfflineCause cause, string reason, Exception failure)
        => _storage.TakeOffline(cause, reason, failure);

    internal (PageId PageId, int SlotIndex) Insert(StorageTransaction transaction, ulong owner, ReadOnlySpan<byte> record)
        => _storage.InsertRow(transaction, owner, record);

    internal (PageId PageId, int SlotIndex) Upsert(StorageTransaction transaction, ulong owner,
        (PageId PageId, int SlotIndex)? location, ReadOnlySpan<byte> record)
    {
        if (location is null) { return Insert(transaction, owner, record); }

        VerifyOwner(owner, location.Value.PageId, location.Value.SlotIndex);
        try
        {
            _storage.UpdateRow(transaction, location.Value.PageId, location.Value.SlotIndex, record);
            return location.Value;
        }
        catch (SlottedPageException)
        {
            // The same bracket still owns the checked location.
            _storage.DeleteRow(transaction, location.Value.PageId, location.Value.SlotIndex);
            return Insert(transaction, owner, record);
        }
    }

    // Storage derives the owner and schedules any empty-page release from the slot itself.
    internal void Delete(StorageTransaction transaction, ulong owner, PageId pageId, int slotIndex)
    {
        VerifyOwner(owner, pageId, slotIndex);
        _storage.DeleteRow(transaction, pageId, slotIndex);
    }

    private void VerifyOwner(ulong owner, PageId pageId, int slotIndex)
    {
        ulong actual = _storage.PageManager.GetPageOwner(pageId);
        if (actual != owner)
        {
            throw new StorageCorruptionException(pageId, slotIndex,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerMismatch, owner, actual));
        }
    }

    private sealed class DebugView
    {
        public DebugView(SqlCatalogStorage storage) { }
    }
}
