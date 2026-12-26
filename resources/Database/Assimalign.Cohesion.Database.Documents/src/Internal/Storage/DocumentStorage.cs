using System;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Catalog records and document chunks occupy separate chains of slotted pages.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("DocumentStorage {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentStorage.DebugView))]
internal sealed partial class DocumentStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    private DocumentStorage(StorageStream data, StorageStream journal, StorageStream backup)
        : base(StorageModel.Document, data, journal, backup) => Records = new DocumentTransactionRecordSpace(this);

    // Resolve durability before either initial page is written.
    public static DocumentStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name, StorageCommitDurability? durability)
    {
        var storage = new DocumentStorage(data, journal, backup);
        storage.ConfigureCommitDurability(durability, $"{nameof(DocumentStorage)} ({name})");
        storage.InitializeNew((Name)name);
        return storage;
    }

    // Recovery needs the policy before its first flush. The engine defers checkpointing
    // until it has read the transaction records that truncation would discard.
    // The check reads the recovered pages before recovery writes them, so a file it refuses stays as it was.
    public static DocumentStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen,
        StorageCommitDurability? durability, Action<DocumentStorage>? validate = null)
    {
        var storage = new DocumentStorage(data, journal, backup);
        try
        {
            storage.ConfigureCommitDurability(durability, nameof(DocumentStorage));
            storage.OpenExisting(checkpointOnOpen, validate: validate is null ? null : () => validate(storage));
            return storage;
        }
        catch
        {
            storage.Dispose();
            throw;
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.Internal.DocumentStorage _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentStorage value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Transactions.TransactionRecordSpace Records => _target.Records;
        public global::Assimalign.Cohesion.Database.Storage.StorageId Id => _target.Id;
        public global::Assimalign.Cohesion.Database.Storage.Name Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Storage.StorageModel Model => _target.Model;
    }
}
