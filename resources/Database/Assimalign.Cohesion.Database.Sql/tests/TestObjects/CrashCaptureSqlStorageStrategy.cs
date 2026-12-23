using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// A storage strategy for crash-simulation tests: every database's three streams
/// are durability-gated in memory (the data stream is write-through — worst-case
/// steal; the journal is durable only up to its last flush), and
/// <see cref="CaptureDurableImages"/> returns the byte images a real crash would
/// leave behind. A second strategy constructed over those images "reopens the
/// files" — both data and journal travel together, as they must.
/// With None durability, images model a process crash instead: every OS write survives,
/// including journal writes, without making a power-loss guarantee for unflushed bytes.
/// </summary>
internal sealed class CrashCaptureSqlStorageStrategy : SqlTestStorageStrategy
{
    private readonly Dictionary<string, (GatedStream Data, GatedStream Journal, GatedStream Backup)> _live = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (byte[] Data, byte[] Journal, byte[] Backup)> _images = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private readonly StorageCommitDurability _durability;
    private CrashPointRecorder? _recorder;

    /// <summary>
    /// Initializes an empty strategy (databases are created through the engine).
    /// </summary>
    /// <param name="durability">The commit policy, also selecting power-loss or process-crash images.</param>
    public CrashCaptureSqlStorageStrategy(StorageCommitDurability durability = StorageCommitDurability.Synchronous)
    {
        _durability = durability;
    }

    private CrashCaptureSqlStorageStrategy(Dictionary<string, (byte[] Data, byte[] Journal, byte[] Backup)> images, StorageCommitDurability durability)
    {
        _images = images;
        _durability = durability;
    }

    internal StorageCommitDurability Durability => _durability;

    internal bool UnixSparseGrowth { get; set; }
    internal long VolumeCapacityBytes { get; set; } = long.MaxValue;
    internal long PeakAllocatedBytes { get; private set; }
    internal int CapacityFailures { get; private set; }
    internal long AllocatedBytes
    {
        get
        {
            lock (_sync)
            {
                long bytes = 0;
                foreach (var streams in _live.Values) { bytes += streams.Data.ChargedBytes + streams.Journal.ChargedBytes + streams.Backup.ChargedBytes; }
                return bytes;
            }
        }
    }

    private void OnGrowing(long growth)
    {
        long next = AllocatedBytes + growth;
        if (next > VolumeCapacityBytes)
        {
            CapacityFailures++;
            throw new IOException("Faked volume filled");
        }
        PeakAllocatedBytes = Math.Max(PeakAllocatedBytes, next);
    }

    internal void ObserveDataReads(string databaseName, Action<long, int>? observer)
    {
        lock (_sync) { _live[Key(databaseName, false)].Data.ReadStarting = observer; }
    }

    internal void ObserveDataWrites(string databaseName, Action? observer)
    {
        lock (_sync) { _live[Key(databaseName, false)].Data.WriteStarting = observer; }
    }

    internal int JournalFlushes(string databaseName) => JournalFlushes(databaseName, false);
    internal int CatalogJournalFlushes(string databaseName) => JournalFlushes(databaseName, true);

    private int JournalFlushes(string databaseName, bool catalog)
    {
        lock (_sync) { return _live[Key(databaseName, catalog)].Journal.FlushCount; }
    }

    internal long DataPageWrites(string databaseName) => PageWrites(databaseName, false);
    internal long CatalogPageWrites(string databaseName) => PageWrites(databaseName, true);

    internal long PageWrites(string databaseName)
    {
        lock (_sync)
        {
            return _live[Key(databaseName, false)].Data.PageWrites + _live[Key(databaseName, true)].Data.PageWrites;
        }
    }

    private long PageWrites(string databaseName, bool catalog)
    {
        lock (_sync) { return _live[Key(databaseName, catalog)].Data.PageWrites; }
    }

    /// <summary>
    /// Captures the durable byte image of every storage this strategy has created
    /// or opened — the state a process crash would leave on disk — and returns a
    /// fresh strategy that opens databases from those images. A storage this
    /// strategy holds an image of but never opened carries its image forward
    /// unchanged, as an untouched file would.
    /// </summary>
    /// <returns>A strategy over the crash images.</returns>
    public CrashCaptureSqlStorageStrategy CaptureDurableImages()
    {
        lock (_sync)
        {
            return new CrashCaptureSqlStorageStrategy(CaptureImagesLocked(), _durability);
        }
    }

    /// <summary>
    /// Starts recording a crash point before every storage write and after every change
    /// to the retained image: each write-through write, flush, and length change.
    /// A crash point is the set of images under the selected persistence contract a process
    /// crash at that instant would leave behind, so reopening every recorded point
    /// crashes the work in between at every place it touches a file. The recording
    /// starts with the images as they are when it is armed and stops when the returned
    /// recorder is disposed.
    /// </summary>
    /// <returns>The recorder whose <see cref="CrashPointRecorder.Points"/> collect the crash points.</returns>
    /// <exception cref="InvalidOperationException">A recording is already running.</exception>
    public CrashPointRecorder RecordCrashPoints()
    {
        lock (_sync)
        {
            if (_recorder is not null)
            {
                throw new InvalidOperationException("Crash points are already being recorded.");
            }

            _recorder = new CrashPointRecorder(this);
            _recorder.Add(CaptureImagesLocked());
            return _recorder;
        }
    }

    private Dictionary<string, (byte[] Data, byte[] Journal, byte[] Backup)> CaptureImagesLocked()
    {
        var images = new Dictionary<string, (byte[] Data, byte[] Journal, byte[] Backup)>(_images, StringComparer.OrdinalIgnoreCase);

        foreach (var (name, streams) in _live)
        {
            images[name] = (streams.Data.CaptureDurable(), streams.Journal.CaptureDurable(), streams.Backup.CaptureDurable());
        }

        return images;
    }

    internal Action? DurableChanged { get; set; }
    internal Action? DataDurableChanged { get; set; }
    internal Action? CatalogDurableChanged { get; set; }
    internal Action? CatalogWriteStarting { get; set; }
    internal Action<bool>? StorageCreated { get; set; }

    private void OnWriteStarting(bool catalog)
    {
        lock (_sync)
        {
            _recorder?.Add(CaptureImagesLocked());
        }
        if (catalog) { CatalogWriteStarting?.Invoke(); }
    }

    private void OnDurableChange(bool catalog)
    {
        DurableChanged?.Invoke();
        lock (_sync)
        {
            _recorder?.Add(CaptureImagesLocked());
        }
        (catalog ? CatalogDurableChanged : DataDurableChanged)?.Invoke();
    }

    private void StopRecording(CrashPointRecorder recorder)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_recorder, recorder))
            {
                _recorder.Add(CaptureImagesLocked());
                _recorder = null;
            }
        }
    }

    /// <summary>
    /// The crash points <see cref="RecordCrashPoints"/> collected: the durable images
    /// before the first recorded change, before each write, after every change, and when the recording
    /// stopped. Consecutive identical points are kept, so the count measures how many
    /// durable changes the recorded work made.
    /// </summary>
    public sealed class CrashPointRecorder : IDisposable
    {
        private readonly CrashCaptureSqlStorageStrategy _owner;
        private readonly List<Dictionary<string, (byte[] Data, byte[] Journal, byte[] Backup)>> _points = [];

        internal CrashPointRecorder(CrashCaptureSqlStorageStrategy owner)
        {
            _owner = owner;
        }

        /// <summary>
        /// Gets the number of recorded crash points.
        /// </summary>
        public int Count
        {
            get
            {
                lock (_owner._sync)
                {
                    return _points.Count;
                }
            }
        }

        /// <summary>
        /// Returns a strategy that opens databases from the images of one crash point, as a
        /// restarted process would find its files.
        /// </summary>
        /// <param name="index">The crash point, from 0 to <see cref="Count"/> - 1.</param>
        /// <returns>A strategy over that crash point's images.</returns>
        public CrashCaptureSqlStorageStrategy Open(int index)
        {
            lock (_owner._sync)
            {
                var images = new Dictionary<string, (byte[] Data, byte[] Journal, byte[] Backup)>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, image) in _points[index])
                {
                    images[name] = ((byte[])image.Data.Clone(), (byte[])image.Journal.Clone(), (byte[])image.Backup.Clone());
                }

                return new CrashCaptureSqlStorageStrategy(images, _owner._durability);
            }
        }

        /// <inheritdoc />
        public void Dispose() => _owner.StopRecording(this);

        internal void Add(Dictionary<string, (byte[] Data, byte[] Journal, byte[] Backup)> point) => _points.Add(point);
    }

    /// <summary>
    /// Gets the current durable byte image of one file set: what an opened storage
    /// has made durable so far, or the image a never-opened one was given.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <param name="catalog">True for the database's catalog file set; false for its data set.</param>
    /// <returns>Copies of the storage's data, journal and backup images.</returns>
    public (byte[] Data, byte[] Journal, byte[] Backup) GetDurableImage(string databaseName, bool catalog = false)
    {
        string key = Key(databaseName, catalog);
        lock (_sync)
        {
            if (_live.TryGetValue(key, out var streams))
            {
                return (streams.Data.CaptureDurable(), streams.Journal.CaptureDurable(), streams.Backup.CaptureDurable());
            }

            if (_images.TryGetValue(key, out var image))
            {
                return ((byte[])image.Data.Clone(), (byte[])image.Journal.Clone(), (byte[])image.Backup.Clone());
            }

            throw new KeyNotFoundException($"Crash-capture storage for '{key}' does not exist.");
        }
    }

    internal (byte[] Data, byte[] Journal, byte[] Backup) CatalogImage(string databaseName)
        => GetDurableImage(databaseName, catalog: true);

    /// <summary>
    /// Yields the two strategies' images for each storage, in catalog then data order.
    /// </summary>
    internal IEnumerable<((byte[] Data, byte[] Journal, byte[] Backup) Before, (byte[] Data, byte[] Journal, byte[] Backup) After)>
        CompareDurableImages(string databaseName, CrashCaptureSqlStorageStrategy other)
    {
        foreach (bool catalog in new[] { true, false })
        {
            yield return (GetDurableImage(databaseName, catalog), other.GetDurableImage(databaseName, catalog));
        }
    }

    /// <summary>
    /// Writes the durable images to an existing database directory in data then catalog order.
    /// </summary>
    internal void WriteDurableImages(string databaseName, string directory)
    {
        foreach (bool catalog in new[] { false, true })
        {
            var image = GetDurableImage(databaseName, catalog);
            string prefix = Path.Combine(directory, GetFileSet(catalog));
            File.WriteAllBytes(prefix + ".dat", image.Data);
            File.WriteAllBytes(prefix + ".log", image.Journal);
            File.WriteAllBytes(prefix + ".bak", image.Backup);
        }
    }

    /// <inheritdoc />
    protected override SqlStorage CreateStorageCore(Target target)
    {
        string key = target.StorageKey;
        lock (_sync)
        {
            if (_live.ContainsKey(key))
            {
                throw DatabaseException.CreateEngineFailure("CK03001", $"Crash-capture storage for '{key}' already exists.");
            }

            // Data write-through: the worst case for steal (every page write is
            // immediately "on disk"); the journal honors flush-gated durability.
            // None promises process-crash persistence only: retain bytes written to the OS,
            // without pretending that its unflushed journal survives a power loss.
            bool catalog = target.IsCatalog;
            Action changed = () => OnDurableChange(catalog);
            Action writing = () => OnWriteStarting(catalog);
            var streams = (Data: new GatedStream(writeThrough: true, changed, writing, OnGrowing, () => UnixSparseGrowth),
                Journal: new GatedStream(writeThrough: _durability == StorageCommitDurability.None, changed, writing, OnGrowing, () => UnixSparseGrowth),
                Backup: new GatedStream(writeThrough: true, changed, writing, OnGrowing, () => UnixSparseGrowth));
            _live[key] = streams;
            if (!catalog) { _images[CreationKey(target.Name)] = (System.Text.Encoding.UTF8.GetBytes(CreationSignature), [], []); }
            var storage = SqlStorage.Create(new StorageStream(new SimulatedDurableFileHandle(streams.Data)),
                new StorageStream(new SimulatedDurableFileHandle(streams.Journal)),
                new StorageStream(new SimulatedDurableFileHandle(streams.Backup)), target.Label, _durability);
            try
            {
                StorageCreated?.Invoke(catalog);
                return storage;
            }
            catch
            {
                storage.Dispose();
                throw;
            }
        }
    }

    /// <inheritdoc />
    protected override SqlStorage OpenStorageCore(Target target, CancellationToken cancellationToken, bool readOnly)
    {
        string key = target.StorageKey;
        lock (_sync)
        {
            if (!_images.TryGetValue(key, out var image))
            {
                throw DatabaseException.CreateEngineFailure("CK06005", $"Crash-capture storage for '{key}' does not exist.");
            }

            if (readOnly) { return ProbeStorageCore(target)!.Open(); }
            bool catalog = target.IsCatalog;
            Action changed = () => OnDurableChange(catalog);
            Action writing = () => OnWriteStarting(catalog);
            var streams = (Data: new GatedStream(image.Data, writeThrough: true, changed, writing, OnGrowing, () => UnixSparseGrowth),
                Journal: new GatedStream(image.Journal, writeThrough: _durability == StorageCommitDurability.None, changed, writing, OnGrowing, () => UnixSparseGrowth),
                Backup: new GatedStream(image.Backup, writeThrough: true, changed, writing, OnGrowing, () => UnixSparseGrowth));
            _live[key] = streams;

            // Deferred checkpoint per the strategy contract: the engine analyzes
            // the recovered journal before truncation.
            return SqlStorage.Open(new StorageStream(new SimulatedDurableFileHandle(streams.Data)),
                new StorageStream(new SimulatedDurableFileHandle(streams.Journal)),
                new StorageStream(new SimulatedDurableFileHandle(streams.Backup)), checkpointOnOpen: false, _durability, cancellationToken);
        }
    }

    /// <inheritdoc />
    public override void DropStorage(string databaseName)
    {
        lock (_sync)
        {
            _images.Remove(CreationKey(databaseName));
            foreach (bool catalog in new[] { false, true })
            {
                _live.Remove(Key(databaseName, catalog));
                _images.Remove(Key(databaseName, catalog));
            }
        }
    }

    /// <inheritdoc />
    protected override bool StorageExistsCore(Target target)
    {
        string key = target.StorageKey;
        lock (_sync)
        {
            return _live.ContainsKey(key) || _images.ContainsKey(key);
        }
    }

    internal override IEnumerable<DatabaseName> GetDatabaseNames()
    {
        const string suffix = "/" + DataFileSet;
        lock (_sync)
        {
            return _live.Keys.Union(_images.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(key => key.EndsWith(suffix, StringComparison.Ordinal))
                .Select(key => new DatabaseName(key[..^suffix.Length])).ToArray();
        }
    }

    internal Exception? DataProbeFailure { get; set; }

    protected override SqlStorageProbe? ProbeStorageCore(Target target)
    {
        if (!StorageExistsCore(target)) { return null; }
        var image = GetDurableImage(target.Name, target.IsCatalog);
        var probe = new SqlStorageProbe(image.Data.LongLength, image.Data, image.Journal, image.Backup);
        return !target.IsCatalog && DataProbeFailure is { } failure
            ? probe with { OpenReadOnly = () => throw failure } : probe;
    }

    protected override SqlStorage RestartStorageCore(Target target)
    {
        lock (_sync)
        {
            _images.Remove(target.StorageKey);
            _live.Remove(target.StorageKey);
            if (!target.IsCatalog) { _images.Remove(CreationKey(target.Name)); }
            return CreateStorageCore(target);
        }
    }

    internal override bool IsCreationPending(string databaseName)
    {
        lock (_sync) { return _images.ContainsKey(CreationKey(databaseName)); }
    }

    internal override void CompleteCreation(string databaseName)
    {
        lock (_sync)
        {
            _images.Remove(CreationKey(databaseName));
            _recorder?.Add(CaptureImagesLocked());
        }
    }

    private static string CreationKey(string databaseName)
        => DatabaseFileNames.GetStorageName(databaseName) + "/" + CreationFileName;

    /// <summary>
    /// Write-through files have a single image. For a flush-gated journal retain
    /// the old bytes of overwritten or truncated chunks until the next flush.
    /// Appends beyond the durable length need no second copy. Only an explicit
    /// crash capture materializes a contiguous file.
    /// </summary>
    internal sealed class GatedStream : Stream
    {
        private const int chunkSize = 8192;
        private readonly List<byte[]> _chunks = [];
        private readonly Dictionary<int, byte[]> _beforeFlush = [];
        private readonly bool _writeThrough;
        private readonly Action _onDurableChange;
        private readonly Action _onWriteStarting;
        private readonly Action<long> _onGrowing;
        private readonly Func<bool> _sparse;
        private int _position;
        private int _length;
        private int _durableLength;
        private long _writtenHighWater;
        private long _pageWrites;

        internal long ChargedBytes => _sparse() ? _writtenHighWater : Length;
        internal int FlushCount { get; private set; }
        internal long PageWrites => Interlocked.Read(ref _pageWrites);
        internal Action<long, int>? ReadStarting { get; set; }
        internal Action? WriteStarting { get; set; }

        internal GatedStream(bool writeThrough, Action onDurableChange, Action onWriteStarting, Action<long> onGrowing, Func<bool> sparse)
            : this([], writeThrough, onDurableChange, onWriteStarting, onGrowing, sparse)
        {
        }

        internal GatedStream(byte[] content, bool writeThrough, Action onDurableChange, Action onWriteStarting, Action<long> onGrowing, Func<bool> sparse)
        {
            _writeThrough = writeThrough;
            _onDurableChange = onDurableChange;
            _onWriteStarting = onWriteStarting;
            _onGrowing = onGrowing;
            _sparse = sparse;
            WriteCore(content);
            _position = 0;
            _durableLength = content.Length;
            _writtenHighWater = content.Length;
        }

        // The file handle serializes stream operations. A crash capture can
        // arrive through another handle, so it shares the chunk lock with edits.
        internal byte[] CaptureDurable()
        {
            lock (_chunks)
            {
                var image = new byte[_durableLength];
                for (int offset = 0; offset < image.Length;)
                {
                    int index = offset / chunkSize;
                    var chunk = _beforeFlush.TryGetValue(index, out var saved) ? saved : _chunks[index];
                    int count = Math.Min(chunkSize, image.Length - offset);
                    chunk.AsSpan(0, count).CopyTo(image.AsSpan(offset));
                    offset += count;
                }
                return image;
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(value, int.MaxValue);
                _position = (int)value;
            }
        }

        public override void Flush()
        {
            lock (_chunks)
            {
                FlushCount++;
                _durableLength = _length;
                _beforeFlush.Clear();
            }
            _onDurableChange();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadStarting?.Invoke(Position, count);
            int available = Math.Min(count, Math.Max(0, _length - _position));
            var target = buffer.AsSpan(offset, available);
            while (!target.IsEmpty)
            {
                int start = _position % chunkSize;
                int take = Math.Min(chunkSize - start, target.Length);
                _chunks[_position / chunkSize].AsSpan(start, take).CopyTo(target);
                _position += take;
                target = target[take..];
            }
            return available;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long start = origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => Position,
                SeekOrigin.End => Length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = checked(start + offset);
            return Position;
        }

        public override void SetLength(long value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, int.MaxValue);
            if (!_sparse()) { _onGrowing(Math.Max(0, value - Length)); }
            _writtenHighWater = Math.Min(_writtenHighWater, value);
            lock (_chunks)
            {
                Resize((int)value);
                _position = Math.Min(_position, _length);
            }
            if (_writeThrough) { _onDurableChange(); }
        }

        private void Resize(int length)
        {
            int count = length == 0 ? 0 : 1 + (length - 1) / chunkSize;
            while (_chunks.Count < count) { _chunks.Add(new byte[chunkSize]); }
            while (_chunks.Count > count)
            {
                int last = _chunks.Count - 1;
                // A removed chunk can itself serve as the pre-image.
                if (!_writeThrough && last * chunkSize < _durableLength)
                {
                    _beforeFlush.TryAdd(last, _chunks[last]);
                }
                _chunks.RemoveAt(last);
            }
            if (length < _length && length % chunkSize != 0)
            {
                // Regrowth must expose zeroes even before the next flush.
                WritableChunk(length).Clear();
            }
            _length = length;
            if (_writeThrough) { _durableLength = length; }
        }

        private Span<byte> WritableChunk(int position)
        {
            int index = position / chunkSize;
            var chunk = _chunks[index];
            if (!_writeThrough && position < _durableLength && !_beforeFlush.ContainsKey(index))
            {
                _beforeFlush.Add(index, (byte[])chunk.Clone());
            }
            return chunk.AsSpan(position % chunkSize);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _onWriteStarting();
            WriteStarting?.Invoke();
            Interlocked.Add(ref _pageWrites, count / 8192);
            _onGrowing(Math.Max(0, Position + count - ChargedBytes));
            _writtenHighWater = Math.Max(_writtenHighWater, Position + count);
            lock (_chunks) { WriteCore(buffer.AsSpan(offset, count)); }
            if (_writeThrough) { _onDurableChange(); }
        }

        private void WriteCore(ReadOnlySpan<byte> data)
        {
            int end = checked(_position + data.Length);
            if (end > _length) { Resize(end); }
            while (!data.IsEmpty)
            {
                var target = WritableChunk(_position);
                int take = Math.Min(target.Length, data.Length);
                data[..take].CopyTo(target);
                _position += take;
                data = data[take..];
            }
        }
    }
}
