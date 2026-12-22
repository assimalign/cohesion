using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.FileSystem;

/// <summary>
/// An in-memory SQL storage strategy whose journals fail writes, or durable flushes, on demand.
/// Failures fire only on the asynchronous flow that armed them, so a test can fail one journal
/// append or fsync of its own call while the engine's background workers keep writing normally.
/// A file set the engine closed can be reopened from the bytes its storage left behind, as files
/// on disk would be.
/// </summary>
/// <remarks>
/// With <c>durable: true</c> the file sets support durable flushes (simulated over memory, as the
/// storage tests' handles do), so the engine commits synchronously and a journal fsync can fail;
/// <see cref="LoseUnconfirmedJournalOnReopen"/> then reopens a journal with only the bytes a
/// durable flush confirmed, as an operating system that dropped the writes a failed fsync covered
/// would leave it (#1243).
/// </remarks>
internal sealed class FaultInjectingJournalSqlStorageStrategy : SqlTestStorageStrategy
{
    private static readonly AsyncLocal<Budget?> _failures = new();
    private static readonly AsyncLocal<Budget?> _flushFailures = new();
    private static readonly AsyncLocal<Budget?> _recordFailures = new();
    private static readonly AsyncLocal<Action?> _beforeCommitFlush = new();

    internal JournalCounters JournalCounters(string databaseName, bool catalog = false)
    {
        lock (_sync) { return _storages[Key(databaseName, catalog)].Journal.Counters; }
    }

    /// <summary>
    /// Gets or sets a callback on this flow before a durable journal flush (#1246).
    /// </summary>
    internal static Action? BeforeCommitFlush
    {
        get => _beforeCommitFlush.Value;
        set => _beforeCommitFlush.Value = value;
    }

    private readonly Dictionary<string, Files> _storages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeviceFaults> _faults = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private readonly bool _durable;
    private bool _failEveryDataRead;

    /// <summary>
    /// Initializes a new instance of the <see cref="FaultInjectingJournalSqlStorageStrategy"/> class.
    /// </summary>
    /// <param name="durable">True for file sets that support durable flushes.</param>
    public FaultInjectingJournalSqlStorageStrategy(bool durable = false)
    {
        _durable = durable;
    }

    /// <summary>
    /// Gets or sets whether a reopen keeps only the journal bytes a durable flush confirmed.
    /// </summary>
    internal bool LoseUnconfirmedJournalOnReopen { get; set; }

    // A page write on the statement's flow, including a dirty-page eviction during apply.
    internal Action<long>? BeforeDataWrite { get; set; }

    internal Action? BeforeCreationComplete { get; set; }

    internal override void CompleteCreation(string databaseName) => BeforeCreationComplete?.Invoke();

    /// <summary>
    /// Gets or sets whether every read of this strategy's data files fails, on every flow: the
    /// engine's background workers included, as a device that refuses reads for a while. A page the
    /// buffer pool holds is not read. (Until #1252 a device refusing journal writes played this
    /// part; a failed journal write now takes the storage offline.)
    /// </summary>
    internal bool FailEveryDataRead
    {
        get => Volatile.Read(ref _failEveryDataRead);
        set => Volatile.Write(ref _failEveryDataRead, value);
    }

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
    /// <param name="databaseName">
    /// Only a journal of this database fails and counts; null for every journal.
    /// </param>
    /// <param name="catalog">With <paramref name="databaseName"/>: true for its catalog file set's journal, false for its data set's.</param>
    /// <returns>The scope that disarms the failure and reports how many failures remain unspent.</returns>
    internal static FailureScope FailJournalFlushes(int flushes, int skip = 0, string? databaseName = null, bool catalog = false)
    {
        var previous = _flushFailures.Value;
        var budget = new Budget { Skip = skip, Fail = flushes, StorageName = databaseName is null ? null : Key(databaseName, catalog) };
        _flushFailures.Value = budget;
        return new FailureScope(_flushFailures, previous, budget);
    }

    // Copy flushed live files before source cleanup, preserving crash-recovery input.
    internal void CopyDatabase(string source, string target)
    {
        lock (_sync)
        {
            foreach (bool catalog in new[] { false, true })
            {
                var files = _storages[Key(source, catalog)];
                _storages[Key(target, catalog)] = new Files(Copy(files.Data, new FaultInjectingDataStream(this)),
                    Copy(files.Journal, new FaultInjectingStream()), Copy(files.Backup, new MemoryStream()));
            }
        }
    }

    /// <summary>
    /// Gets the bytes a file set's data and journal streams hold right now.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="catalog">True for the database's catalog file set; false for its data set.</param>
    internal (byte[] Data, byte[] Journal) Capture(string databaseName, bool catalog = false)
    {
        lock (_sync)
        {
            var files = _storages[Key(databaseName, catalog)];
            return (files.Data.ToArray(), files.Journal.ToArray());
        }
    }

    internal (byte[] Data, byte[] Journal) CaptureCatalog(string databaseName) => Capture(databaseName, catalog: true);

    internal DeviceFaults CatalogFaults(string databaseName) => Faults(databaseName, catalog: true);

    internal static FailureScope FailCatalogJournalFlushes(int flushes, string databaseName)
        => FailJournalFlushes(flushes, databaseName: databaseName, catalog: true);

    internal Func<bool, Exception?>? CreateFailure { get; set; }

    protected override SqlStorage CreateStorageCore(Target target)
    {
        if (CreateFailure?.Invoke(target.IsCatalog) is { } failure) { throw failure; }
        string key = target.StorageKey;
        var files = new Files(new FaultInjectingDataStream(this), new FaultInjectingStream(), new MemoryStream());
        lock (_sync)
        {
            if (!_storages.TryAdd(key, files))
            {
                throw DatabaseException.CreateEngineFailure("CK03001", $"Fault-injecting storage for '{key}' already exists.");
            }
        }

        return SqlStorage.Create(DataStream(files, key), JournalStream(files, key), new StorageStream(files.Backup), target.Label);
    }

    internal Func<bool, Exception?>? OpenFailure { get; set; }

    /// <summary>
    /// Reopens a file set from the bytes its last storage left behind. A memory stream keeps its
    /// bytes after disposal, so this works for a storage the engine closed.
    /// </summary>
    /// <inheritdoc />
    protected override SqlStorage OpenStorageCore(Target target, CancellationToken cancellationToken, bool readOnly)
    {
        if (OpenFailure?.Invoke(target.IsCatalog) is { } failure) { throw failure; }
        string key = target.StorageKey;
        Files files;
        lock (_sync)
        {
            if (!_storages.TryGetValue(key, out var closed))
            {
                throw DatabaseNotFoundException.CreateEngineAbsence("CK03002", $"Database '{target.Name}' does not exist.");
            }

            if (readOnly)
            {
                return SqlStorage.Open(DatabaseMemoryFiles.ReadOnly(closed.Data),
                    DatabaseMemoryFiles.ReadOnly(closed.Journal, LoseUnconfirmedJournalOnReopen ? closed.Journal.ConfirmedLength : null),
                    DatabaseMemoryFiles.ReadOnly(closed.Backup), checkpointOnOpen: false);
            }

            var journal = Copy(closed.Journal, new FaultInjectingStream());
            if (LoseUnconfirmedJournalOnReopen)
            {
                journal.SetLength(closed.Journal.ConfirmedLength);
            }

            journal.ConfirmedLength = journal.Length;
            files = new Files(Copy(closed.Data, new FaultInjectingDataStream(this)), journal, Copy(closed.Backup, new MemoryStream()));
            _storages[key] = files;
        }

        return SqlStorage.Open(DataStream(files, key), JournalStream(files, key), new StorageStream(files.Backup), checkpointOnOpen: false, durability: null, cancellationToken);
    }

    /// <inheritdoc />
    public override void DropStorage(string databaseName)
    {
        lock (_sync)
        {
            _storages.Remove(Key(databaseName, catalog: false));
            _storages.Remove(Key(databaseName, catalog: true));
        }
    }

    /// <inheritdoc />
    protected override bool StorageExistsCore(Target target)
    {
        lock (_sync)
        {
            return _storages.ContainsKey(target.StorageKey);
        }
    }

    internal override IEnumerable<DatabaseName> GetDatabaseNames()
    {
        const string suffix = "/" + DataFileSet;
        lock (_sync)
        {
            return _storages.Keys
                .Where(key => key.EndsWith(suffix, StringComparison.Ordinal))
                .Select(key => new DatabaseName(key[..^suffix.Length])).ToArray();
        }
    }

    /// <summary>
    /// Gets the device faults of a file set, which fire on every thread, the engine's background
    /// workers included (#1268). They apply to the file sets of a durable strategy, and survive a
    /// reopen of the file set.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="catalog">True for the database's catalog file set; false for its data set.</param>
    internal DeviceFaults Faults(string databaseName, bool catalog = false) => FaultsOf(Key(databaseName, catalog));

    private DeviceFaults FaultsOf(string key)
    {
        lock (_sync)
        {
            if (!_faults.TryGetValue(key, out var faults))
            {
                faults = new DeviceFaults();
                _faults.Add(key, faults);
            }

            return faults;
        }
    }

    private StorageStream DataStream(Files files, string key)
        => _durable ? new StorageStream(FaultsOf(key).WrapData(new DurableMemoryHandle(files.Data, null, null, offset => BeforeDataWrite?.Invoke(offset)))) : new StorageStream(files.Data);

    private StorageStream JournalStream(Files files, string key)
        => _durable ? new StorageStream(FaultsOf(key).WrapJournal(new DurableMemoryHandle(files.Journal, files.Journal, key))) : new StorageStream(files.Journal);

    private static T Copy<T>(MemoryStream source, T target)
        where T : MemoryStream
    {
        target.Write(source.ToArray());
        target.Position = 0;
        return target;
    }

    private static bool Spend(AsyncLocal<Budget?> failures, string? storageName = null)
    {
        if (failures.Value is not { } budget
            || (budget.StorageName is not null && !string.Equals(budget.StorageName, storageName, StringComparison.OrdinalIgnoreCase)))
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

    /// <summary>
    /// The armed failure budget of one calling flow.
    /// </summary>
    internal sealed class FailureScope : IDisposable
    {
        private readonly AsyncLocal<Budget?> _slot;
        private readonly Budget? _previous;
        private readonly Budget _budget;

        /// <summary>
        /// Initializes a new instance of the <see cref="FailureScope"/> class.
        /// </summary>
        /// <param name="slot">The flow-local slot the budget was armed in.</param>
        /// <param name="previous">The failure budget the scope replaced, restored on disposal.</param>
        /// <param name="budget">The failure budget the scope armed.</param>
        public FailureScope(AsyncLocal<Budget?> slot, Budget? previous, Budget budget)
        {
            _slot = slot;
            _previous = previous;
            _budget = budget;
        }

        /// <summary>
        /// Gets the number of armed failures no write or flush has spent yet.
        /// </summary>
        public int Remaining => _budget.Fail;

        /// <summary>
        /// Gets the number of matching write or durable flush attempts on this flow.
        /// </summary>
        public int Attempts => _budget.Attempts;

        public void Dispose() => _slot.Value = _previous;
    }

    /// <summary>
    /// The writes or flushes one calling flow lets through, then fails.
    /// </summary>
    internal sealed class Budget
    {
        /// <summary>
        /// Gets or sets the number of matching attempts.
        /// </summary>
        public int Attempts { get; set; }

        /// <summary>
        /// Gets or sets the number still to let through.
        /// </summary>
        public int Skip { get; set; }

        /// <summary>
        /// Gets or sets the number still to fail.
        /// </summary>
        public int Fail { get; set; }

        /// <summary>
        /// Gets or sets the only file set whose journal the budget fails, or null for every one.
        /// </summary>
        public string? StorageName { get; set; }

        /// <summary>
        /// Gets or sets the record type a failing write carries, or null for any write.
        /// </summary>
        public JournalRecordType? RecordType { get; set; }
    }

    /// <summary>
    /// The data, journal and backup streams of one file set.
    /// </summary>
    private sealed record Files(FaultInjectingDataStream Data, FaultInjectingStream Journal, MemoryStream Backup);

    // Every write funnels through the array overload, so each journal write is counted once: a
    // MemoryStream subclass's span overload would otherwise call back into the array overload.
    private sealed class FaultInjectingStream : JournalTrackingStream
    {
        /// <summary>
        /// Gets or sets the length the last successful durable flush confirmed.
        /// </summary>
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

    // A data file whose reads fail while the strategy says so. Every read funnels through the
    // array overload: a MemoryStream subclass's span overload calls back into it.
    private sealed class FaultInjectingDataStream : MemoryStream
    {
        private readonly FaultInjectingJournalSqlStorageStrategy _owner;

        public FaultInjectingDataStream(FaultInjectingJournalSqlStorageStrategy owner)
        {
            _owner = owner;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_owner.FailEveryDataRead)
            {
                throw new IOException("Injected data read failure.");
            }

            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            var array = new byte[buffer.Length];
            int read = Read(array, 0, array.Length);
            array.AsSpan(0, read).CopyTo(buffer);
            return read;
        }

        public override int ReadByte()
        {
            var one = new byte[1];
            return Read(one, 0, 1) == 0 ? -1 : one[0];
        }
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
        private readonly string? _storageName;
        private readonly Action<long>? _beforeWrite;
        private readonly object _gate = new();

        public DurableMemoryHandle(MemoryStream stream, FaultInjectingStream? journal, string? storageName, Action<long>? beforeWrite = null)
        {
            _stream = stream;
            _journal = journal;
            _storageName = storageName;
            _beforeWrite = beforeWrite;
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
            _beforeWrite?.Invoke(offset);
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
            if (durable && _journal is null && _flushFailures.Value is { StorageName: null } budget)
            {
                budget.Attempts++;
            }

            if (!durable || _journal is null)
            {
                return;
            }

            _beforeCommitFlush.Value?.Invoke();

            if (Spend(_flushFailures, _storageName))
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

        // The memory stream outlives the handle, so a closed file set can be reopened.
        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => default;
    }
}
