using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.FileSystem;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// An in-memory document storage strategy whose journal fails writes, or durable flushes, on
/// demand. Failures fire only on the asynchronous flow that armed them, so a test can fail one
/// journal append or fsync of its own call while the engine's background workers keep writing
/// normally. A database the engine closed can be reopened from the bytes its storage left behind,
/// as a file set would be.
/// </summary>
/// <remarks>
/// With <c>durable: true</c> the file sets support durable flushes (simulated over memory, as the
/// storage tests' handles do), so the engine commits synchronously and a journal fsync can fail;
/// <see cref="LoseUnconfirmedJournalOnReopen"/> then reopens a journal with only the bytes a
/// durable flush confirmed, as an operating system that dropped the writes a failed fsync covered
/// would leave it (#1243).
/// </remarks>
internal sealed class FaultInjectingJournalStorageStrategy : DocumentStorageStrategy
{
    private static readonly AsyncLocal<Budget?> _failures = new();
    private static readonly AsyncLocal<Budget?> _flushFailures = new();
    private static readonly AsyncLocal<Budget?> _recordFailures = new();
    private static readonly AsyncLocal<Action?> _beforeCommitFlush = new();

    internal JournalCounters JournalCounters(string databaseName)
    {
        lock (_sync) { return _databases[databaseName].Journal.Counters; }
    }

    /// <summary>Gets or sets a callback on this flow before a durable journal flush (#1246).</summary>
    internal static Action? BeforeCommitFlush
    {
        get => _beforeCommitFlush.Value;
        set => _beforeCommitFlush.Value = value;
    }

    internal void DamageOwnerTag(string name, PageId page)
    {
        lock (_sync)
        {
            var data = _databases[name].Data;
            data.Position = (long)page * 8192 + 64;
            data.Write(BitConverter.GetBytes(1000000000UL));
        }
    }
    private readonly Dictionary<string, Files> _databases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeviceFaults> _faults = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private readonly bool _durable;

    /// <summary>Initializes a new instance of the <see cref="FaultInjectingJournalStorageStrategy"/> class.</summary>
    /// <param name="durable">True for file sets that support durable flushes.</param>
    public FaultInjectingJournalStorageStrategy(bool durable = false)
    {
        _durable = durable;
    }

    /// <summary>
    /// Gets or sets whether a reopen keeps only the journal bytes a durable flush confirmed.
    /// </summary>
    internal bool LoseUnconfirmedJournalOnReopen { get; set; }

    /// <summary>
    /// Fails <paramref name="writes"/> journal writes made on the calling flow, after letting the
    /// next <paramref name="skip"/> writes through, until the returned scope is disposed.
    /// </summary>
    /// <param name="writes">The number of writes to fail.</param>
    /// <param name="skip">The number of writes to let through before the first failure.</param>
    /// <remarks>
    /// Since #1252 an append writes nothing: the journal's append buffer drains at a commit, a
    /// reader, the write-ahead gate, a checkpoint, a full buffer and a close, and each drain is one
    /// write. A failed one takes the storage offline. To lose a given record, fail the drain that
    /// carries it with <see cref="FailJournalWritesContaining"/>.
    /// </remarks>
    /// <returns>The scope that disarms the failure and reports how many failures remain unspent.</returns>
    internal static FailureScope FailJournalWrites(int writes, int skip = 0)
    {
        var previous = _failures.Value;
        var budget = new Budget { Skip = skip, Fail = writes };
        _failures.Value = budget;
        return new FailureScope(_failures, previous, budget);
    }

    /// <summary>
    /// Fails the next <paramref name="writes"/> journal writes made on the calling flow that carry a
    /// record of <paramref name="type"/>, until the returned scope is disposed; every other write
    /// goes through.
    /// </summary>
    /// <param name="type">The record type a failing write carries.</param>
    /// <param name="writes">The number of such writes to fail.</param>
    /// <remarks>
    /// Since #1252 a record reaches the journal file with the drain of the append buffer that
    /// carries it, wherever that drain happens, so a test loses one record by failing that drain.
    /// The record is read off the frames on the wire (<see cref="JournalFrames"/>); the failed
    /// write takes the storage offline.
    /// </remarks>
    /// <returns>The scope that disarms the failure and reports how many failures remain unspent.</returns>
    internal static FailureScope FailJournalWritesContaining(JournalRecordType type, int writes = 1)
    {
        var previous = _recordFailures.Value;
        var budget = new Budget { Fail = writes, RecordType = type };
        _recordFailures.Value = budget;
        return new FailureScope(_recordFailures, previous, budget);
    }

    /// <summary>
    /// Fails <paramref name="flushes"/> durable journal flushes made on the calling flow, after
    /// letting the next <paramref name="skip"/> through, until the returned scope is disposed.
    /// The journal's bytes stay as they were written, as an operating system's cache keeps them.
    /// </summary>
    /// <param name="flushes">The number of durable flushes to fail.</param>
    /// <param name="skip">The number of durable flushes to let through before the first failure.</param>
    /// <returns>The scope that disarms the failure and reports how many failures remain unspent.</returns>
    internal static FailureScope FailJournalFlushes(int flushes, int skip = 0)
    {
        var previous = _flushFailures.Value;
        var budget = new Budget { Skip = skip, Fail = flushes };
        _flushFailures.Value = budget;
        return new FailureScope(_flushFailures, previous, budget);
    }

    /// <summary>
    /// Copies a database's file set to another database name, as copying its directory would: the
    /// copy's file header still names the original, so a storage opened over it carries the
    /// original's name (owner decision 25 review). Device faults are armed per database name, so
    /// the copy's faults are its own.
    /// </summary>
    /// <param name="source">The database whose files are copied; its storage should be closed.</param>
    /// <param name="target">The name the copy is opened under.</param>
    internal void CopyDatabase(string source, string target)
    {
        lock (_sync)
        {
            var files = _databases[source];
            _databases[target] = new Files(
                Copy(files.Data, new MemoryStream()),
                Copy(files.Journal, new FaultInjectingStream { ConfirmedLength = files.Journal.ConfirmedLength }),
                Copy(files.Backup, new MemoryStream()));
        }
    }

    /// <summary>
    /// Gets the bytes a database's data and journal streams hold right now.
    /// </summary>
    /// <param name="databaseName">The database's name.</param>
    internal (byte[] Data, byte[] Journal) Capture(string databaseName)
    {
        lock (_sync)
        {
            var files = _databases[databaseName];
            return (files.Data.ToArray(), files.Journal.ToArray());
        }
    }

    public override DocumentStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
    {
        var files = new Files(new MemoryStream(), new FaultInjectingStream(), new MemoryStream());
        lock (_sync)
        {
            _databases[databaseName.ToString()] = files;
        }

        return DocumentStorage.Create(DataStream(files, databaseName.ToString()), JournalStream(files, databaseName.ToString()),
            new StorageStream(files.Backup), databaseName.ToString(), durability);
    }

    /// <summary>
    /// Reopens a database from the bytes its last storage left behind. A memory stream keeps its
    /// bytes after disposal, so this works for a storage the engine closed.
    /// </summary>
    internal Exception? OpenFailure { get; set; }

    public override DocumentStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability, bool readOnly = false)
    {
        if (OpenFailure is { } failure) { throw failure; }
        Files files;
        lock (_sync)
        {
            if (!_databases.TryGetValue(databaseName.ToString(), out var closed))
            {
                throw DatabaseNotFoundException.CreateEngineAbsence("CK03002", $"Database '{databaseName}' does not exist.");
            }

            if (readOnly)
            {
                return DocumentStorage.Open(DatabaseMemoryFiles.ReadOnly(closed.Data),
                    DatabaseMemoryFiles.ReadOnly(closed.Journal, LoseUnconfirmedJournalOnReopen ? closed.Journal.ConfirmedLength : null),
                    DatabaseMemoryFiles.ReadOnly(closed.Backup), checkpointOnOpen: false);
            }

            var journal = Copy(closed.Journal, new FaultInjectingStream());
            if (LoseUnconfirmedJournalOnReopen)
            {
                journal.SetLength(closed.Journal.ConfirmedLength);
            }

            journal.ConfirmedLength = journal.Length;
            files = new Files(Copy(closed.Data, new MemoryStream()), journal, Copy(closed.Backup, new MemoryStream()));
            _databases[databaseName.ToString()] = files;
        }

        return DocumentStorage.Open(DataStream(files, databaseName.ToString()), JournalStream(files, databaseName.ToString()),
            new StorageStream(files.Backup), checkpointOnOpen: false, durability);
    }

    public override void DropStorage(DatabaseName databaseName)
    {
        lock (_sync)
        {
            _databases.Remove(databaseName.ToString());
        }
    }

    public override bool StorageExists(DatabaseName databaseName)
    {
        lock (_sync)
        {
            return _databases.ContainsKey(databaseName.ToString());
        }
    }

    public override IEnumerable<DatabaseName> GetDatabaseNames()
    {
        string[] names;
        lock (_sync)
        {
            names = [.. _databases.Keys];
        }

        foreach (string name in names)
        {
            yield return new DatabaseName(name);
        }
    }

    /// <summary>
    /// Gets the device faults of a database's file set, which fire on every thread, the engine's
    /// background workers included (#1268). They apply to the file sets of a durable strategy, and
    /// survive a reopen of the database.
    /// </summary>
    /// <param name="databaseName">The database's name.</param>
    internal DeviceFaults Faults(string databaseName)
    {
        lock (_sync)
        {
            if (!_faults.TryGetValue(databaseName, out var faults))
            {
                faults = new DeviceFaults();
                _faults.Add(databaseName, faults);
            }

            return faults;
        }
    }

    private StorageStream DataStream(Files files, string databaseName)
        => _durable ? new StorageStream(Faults(databaseName).WrapData(new DurableMemoryHandle(files.Data, null))) : new StorageStream(files.Data);

    private StorageStream JournalStream(Files files, string databaseName)
        => _durable ? new StorageStream(Faults(databaseName).WrapJournal(new DurableMemoryHandle(files.Journal, files.Journal))) : new StorageStream(files.Journal);

    private static T Copy<T>(MemoryStream source, T target)
        where T : MemoryStream
    {
        target.Write(source.ToArray());
        target.Position = 0;
        return target;
    }

    private static bool Spend(AsyncLocal<Budget?> failures)
    {
        if (failures.Value is not { } budget)
        {
            return false;
        }

        budget.Attempts++;

        if (budget.Skip > 0)
        {
            budget.Skip--;
            return false;
        }

        if (budget.Fail > 0)
        {
            budget.Fail--;
            return true;
        }

        return false;
    }

    // Spends the calling flow's record budget when the write carries a record of its type.
    private static bool SpendCarrying(ReadOnlySpan<byte> written)
    {
        if (_recordFailures.Value is not { RecordType: { } type, Fail: > 0 } budget || !JournalFrames.Carries(written, type))
        {
            return false;
        }

        budget.Fail--;
        return true;
    }

    /// <summary>The armed failure budget of one calling flow.</summary>
    internal sealed class FailureScope : IDisposable
    {
        private readonly AsyncLocal<Budget?> _slot;
        private readonly Budget? _previous;
        private readonly Budget _budget;

        /// <summary>Initializes a new instance of the <see cref="FailureScope"/> class.</summary>
        /// <param name="slot">The flow-local slot the budget was armed in.</param>
        /// <param name="previous">The failure budget the scope replaced, restored on disposal.</param>
        /// <param name="budget">The failure budget the scope armed.</param>
        public FailureScope(AsyncLocal<Budget?> slot, Budget? previous, Budget budget)
        {
            _slot = slot;
            _previous = previous;
            _budget = budget;
        }

        /// <summary>Gets the number of armed failures no write or flush has spent yet.</summary>
        public int Remaining => _budget.Fail;

        /// <summary>Gets the number of matching write or durable flush attempts on this flow.</summary>
        public int Attempts => _budget.Attempts;

        public void Dispose() => _slot.Value = _previous;
    }

    /// <summary>The writes or flushes one calling flow lets through, then fails.</summary>
    internal sealed class Budget
    {
        /// <summary>Gets or sets the number of matching attempts.</summary>
        public int Attempts { get; set; }

        /// <summary>Gets or sets the number still to let through.</summary>
        public int Skip { get; set; }

        /// <summary>Gets or sets the number still to fail.</summary>
        public int Fail { get; set; }

        /// <summary>Gets or sets the record type a failing write carries, or null for any write.</summary>
        public JournalRecordType? RecordType { get; set; }
    }

    /// <summary>The data, journal and backup streams of one database.</summary>
    private sealed record Files(MemoryStream Data, FaultInjectingStream Journal, MemoryStream Backup);

    // Every write funnels through the array overload, so each journal frame is counted once: a
    // MemoryStream subclass's span overload would otherwise call back into the array overload.
    private sealed class FaultInjectingStream : JournalTrackingStream
    {
        /// <summary>Gets or sets the length the last successful durable flush confirmed.</summary>
        public long ConfirmedLength { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Spend(_failures) || SpendCarrying(buffer.AsSpan(offset, count)))
            {
                throw new IOException("Injected journal write failure.");
            }

            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);

        public override void WriteByte(byte value) => Write([value], 0, 1);
    }

    /// <summary>
    /// A positional handle over a memory stream that claims durable flushes: explicit simulated
    /// durability for the engine's recovery tests, never a claim that memory survives power loss.
    /// A journal's durable flush can fail on demand, and a successful one records the length it
    /// confirmed.
    /// </summary>
    private sealed class DurableMemoryHandle : IFileSystemFileHandle
    {
        private readonly MemoryStream _stream;
        private readonly FaultInjectingStream? _journal;
        private readonly object _gate = new();

        public DurableMemoryHandle(MemoryStream stream, FaultInjectingStream? journal)
        {
            _stream = stream;
            _journal = journal;
        }

        public long Length { get { lock (_gate) { return _stream.Length; } } }

        public bool SupportsDurableFlush => true;

        public int Read(Span<byte> buffer, long offset)
        {
            lock (_gate)
            {
                _stream.Position = offset;
                return _stream.Read(buffer);
            }
        }

        public ValueTask<int> ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellationToken = default)
            => new(Read(buffer.Span, offset));

        public void Write(ReadOnlySpan<byte> buffer, long offset)
        {
            lock (_gate)
            {
                _stream.Position = offset;
                _stream.Write(buffer);
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, long offset, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span, offset);
            return default;
        }

        public void SetLength(long length)
        {
            lock (_gate)
            {
                _stream.SetLength(length);
            }
        }

        public void Flush(bool durable)
        {
            // An unfiltered scope counts data fsyncs too; only journal fsyncs can fail here.
            if (durable && _journal is null && _flushFailures.Value is { } budget)
            {
                budget.Attempts++;
            }

            if (!durable || _journal is null)
            {
                return;
            }

            _beforeCommitFlush.Value?.Invoke();

            if (Spend(_flushFailures))
            {
                throw new IOException("Injected journal fsync failure.");
            }

            lock (_gate)
            {
                _journal.ConfirmedLength = _journal.Length;
            }
        }

        public ValueTask FlushAsync(bool durable, CancellationToken cancellationToken = default)
        {
            Flush(durable);
            return default;
        }

        // The memory stream outlives the handle, so a closed database can be reopened.
        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => default;
    }
}
