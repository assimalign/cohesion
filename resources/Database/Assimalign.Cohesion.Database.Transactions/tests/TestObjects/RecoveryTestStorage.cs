using System;
using System.IO;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

// Reopen actual crash images with the engine's deferred checkpoint or a read-only probe.
internal sealed class RecoveryTestStorage : Storage.Storage
{
    private readonly CountingStream _log;

    internal RecoveryTestStorage(byte[] data, byte[] journal, bool readOnly, bool checkpointOnOpen = false)
        : this(new MemoryStream((byte[])data.Clone(), writable: !readOnly), new CountingStream(journal), checkpointOnOpen)
    {
    }

    private RecoveryTestStorage(Stream data, CountingStream log, bool checkpointOnOpen)
        : base(StorageModel.Custom, new StorageStream(data), new StorageStream(log), StorageStream.FromInMemory())
    {
        _log = log;
        CommitDurability = StorageCommitDurability.None;
        OpenExisting(checkpointOnOpen);
    }

    internal StorageJournal Log => WriteAheadLog;
    internal int JournalReads => _log.Reads;

    private sealed class CountingStream : MemoryStream
    {
        internal CountingStream(byte[] bytes)
        {
            Write(bytes);
            Position = 0;
        }

        internal int Reads { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            Reads++;
            return base.Read(buffer);
        }
    }
}
