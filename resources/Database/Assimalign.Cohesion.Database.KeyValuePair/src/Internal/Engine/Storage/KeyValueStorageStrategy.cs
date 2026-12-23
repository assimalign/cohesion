using System;
using System.Collections.Generic;
using System.IO;

using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Owns the three streams of a database, either on disk under its lower-case storage
/// name or in memory. The header retains the name's display spelling.
/// </summary>
internal abstract class KeyValueStorageStrategy
{
    internal const string DataFileSet = "keyvalue";

    /// <summary>
    /// Claims the database name and initializes its files.
    /// </summary>
    public abstract KeyValueStorage CreateStorage(string databaseName);

    /// <summary>
    /// Opens the database with checkpointing deferred until the coordinator finishes recovery.
    /// </summary>
    /// <param name="databaseName">The database name, in any spelling.</param>
    /// <param name="resume">Only the create path of a declaration may complete bootstrap.</param>
    /// <returns>The opened storage.</returns>
    public abstract KeyValueStorage OpenStorage(string databaseName, bool resume = false);

    /// <summary>
    /// Drops the database and its files.
    /// </summary>
    public abstract void DropStorage(string databaseName);

    /// <summary>
    /// Reports whether the database's data file exists.
    /// </summary>
    public abstract bool StorageExists(string databaseName);

    internal abstract IEnumerable<DatabaseName> GetDatabaseNames();

    // Both passes use the same handles. A probe is needed only if replay may change
    // pages or a generation-one header may belong to an unfinished creation.
    internal static KeyValueStorage OpenExisting(string name, StorageStream data, StorageStream journal,
        StorageStream backup, StorageCommitDurability? durability, bool resume)
    {
        if (resume || KeyValueCreation.NeedsValidation(data) || StorageRecoveryJournal.RequiresRecovery(journal, data.Length))
        {
            using var view = KeyValueStorage.Open(Borrow(data), Borrow(journal), Borrow(backup), checkpointOnOpen: false);
            KeyValueCreation.Validate(name, view, resume);
        }
        return KeyValueStorage.Open(data, journal, backup, checkpointOnOpen: false, durability);
    }

    private static StorageStream Borrow(StorageStream source) => new(new ProbeStream(source));

    // Independent cursors keep journal scans and recovered page reads from moving
    // the underlying streams. Disposing the view leaves ownership with the strategy.
    [System.Diagnostics.DebuggerDisplay("ProbeStream {Position}")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(ProbeStream.DebugView))]
    private sealed class ProbeStream : Stream
    {
        private readonly StorageStream _source;

        internal ProbeStream(StorageStream source) => _source = source;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _source.Length;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int count = _source.Read(buffer, Position);
            Position += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        // Inspecting Length would access the borrowed handle.
        private sealed class DebugView
        {
            private readonly ProbeStream _target;

            public DebugView(ProbeStream target) => _target = target;

            public long Position => _target.Position;
            public bool CanRead => _target.CanRead;
            public bool CanWrite => _target.CanWrite;
            public bool CanSeek => _target.CanSeek;
        }
    }
}
