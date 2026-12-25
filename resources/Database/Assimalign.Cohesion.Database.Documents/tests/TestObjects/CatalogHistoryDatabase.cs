using System;
using System.IO;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

/// <summary>
/// A catalog over a storage in memory. Its undo can be made to fail, and it can be opened again from
/// its stored bytes.
/// </summary>
internal sealed class CatalogHistoryDatabase : IAsyncDisposable
{
    private MemoryStream _data = new();
    private MemoryStream _journal = new();
    private FaultingRecordSpace _records;

    internal CatalogHistoryDatabase()
    {
        Storage = DocumentStorage.Create(_data, _journal, new MemoryStream(), "catalog-history");
        _records = new FaultingRecordSpace(Storage);
        Coordinator = new TransactionCoordinator(Storage, Storage.WriteAheadJournal, _records);
        Catalog = DocumentCatalog.Open(Storage, Coordinator);
    }

    internal DocumentStorage Storage { get; private set; }
    internal TransactionCoordinator Coordinator { get; private set; }
    internal DocumentCatalog Catalog { get; private set; }

    /// <summary>
    /// Gets or sets how many more record changes of an undo or a purge succeed before the next one
    /// fails, or null when none fails.
    /// </summary>
    internal int? ChangesBeforeFailure { get => _records.ChangesBeforeFailure; set => _records.ChangesBeforeFailure = value; }

    /// <summary>
    /// Opens the stored bytes again, as after the loss of the process. Recovery takes back what the open
    /// transactions wrote, and all readers are gone.
    /// </summary>
    internal async Task ReopenAsync()
    {
        Storage.WriteAheadJournal.Flush(forceDurable: false);
        var (data, journal) = (Copy(_data), Copy(_journal));
        await DisposeAsync();
        (_data, _journal) = (data, journal);
        Storage = DocumentStorage.Open(_data, _journal, new MemoryStream(), false);
        _records = new FaultingRecordSpace(Storage);
        Coordinator = new TransactionCoordinator(Storage, Storage.WriteAheadJournal, _records);
        var plan = Coordinator.AnalyzeAndScrub();
        Catalog = DocumentCatalog.Open(Storage, Coordinator);
        await Catalog.RecoverIndexesAsync(plan.Aborted);
        Coordinator.CompleteRecovery();
    }

    public async ValueTask DisposeAsync()
    {
        ChangesBeforeFailure = null;
        await Coordinator.DisposeAsync();
        await Storage.DisposeAsync();
    }

    private static MemoryStream Copy(MemoryStream source)
    {
        var copy = new MemoryStream();
        source.WriteTo(copy);
        copy.Position = 0;
        return copy;
    }

    private sealed class FaultingRecordSpace : TransactionRecordSpace
    {
        private readonly DocumentStorage _storage;

        internal FaultingRecordSpace(DocumentStorage storage) => _storage = storage;

        internal int? ChangesBeforeFailure { get; set; }

        protected override void OnUndoScopesChangedCore(TransactionSequence writer, bool active, RecordSpaceVersionStore ledger)
            => _storage.UndoScopesChanged?.Invoke(writer, active);
        protected override void OnTransactionEndedCore(TransactionContext context) => _storage.UndoScopesChanged?.Invoke(context.Sequence, false);
        protected override ReadOnlyMemory<byte> ReadCore(PageId pageId, int slotIndex) => _storage.Records.Read(pageId, slotIndex);
        protected override void UpdateCore(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> record)
        {
            CountChange();
            _storage.Records.Update(transaction, pageId, slotIndex, record);
        }
        protected override void DeleteCore(StorageTransaction transaction, PageId pageId, int slotIndex)
        {
            CountChange();
            _storage.Records.Delete(transaction, pageId, slotIndex);
        }
        protected override ulong PackLocationCore(PageId pageId, int slotIndex) => _storage.Records.PackLocation(pageId, slotIndex);
        protected override (PageId PageId, int SlotIndex) UnpackLocationCore(ulong location) => _storage.Records.UnpackLocation(location);

        private void CountChange()
        {
            if (ChangesBeforeFailure == 0) { throw new IOException("Injected catalog undo failure."); }
            ChangesBeforeFailure--;
        }
    }
}
