using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

/// <summary>
/// A small table with a unique primary key and a nonunique second column. The oracle
/// copies committed rows and each writer's changes. It uses no visibility predicates.
/// </summary>
public sealed class BTreeRowHistoryTests
{
    private const int slots = 6;
    private readonly Row?[] _committed = new Row?[slots];
    private ulong _number;
    private MemoryStream _data = new();
    private MemoryStream _journal = new();
    private UndoIndexTestStorage _storage = null!;
    private TransactionCoordinator _coordinator = null!;
    private BTreeIndexManager _indexes = null!;
    private BTreeIndex _rows = null!;
    private BTreeIndex _secondary = null!;

    private sealed record Row(ulong Number, int Key, int Column, BTreeEntryVersion Version, byte[] Data);

    private sealed class Writer
    {
        internal Writer(TransactionContext context)
        {
            Context = context;
        }

        internal TransactionContext Context { get; }
        internal HashSet<int> Locked { get; } = [];
        internal Dictionary<int, Row?> Changes { get; set; } = [];
        internal TransactionSavepoint? Marker { get; set; }
        internal Dictionary<int, Row?> Saved { get; set; } = [];
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Two trees agree with every snapshot through 1,000 concurrent histories")]
    [InlineData(11941, 32)]
    [InlineData(11942, 3974)]
    public async Task Read_RowHistories_ShouldMatchBothIndexes(int seed, int size)
    {
        var random = new Random(seed);
        await OpenAsync(null);
        int history = 0, step = 0;
        try
        {
            for (; history < 1000; history++)
            {
                var frozen = await _coordinator.BeginAsync(IsolationLevel.Snapshot);
                var original = _committed.ToArray();
                var writers = new[] { await BeginAsync(), await BeginAsync() };
                // The earlier writer can take over a row after the later one commits.
                int slot = random.Next(slots);
                await ChangeAsync(writers[1], slot, 0, size);
                await FinishAsync(writers[1], true);
                writers[1] = await BeginAsync();
                await ChangeAsync(writers[0], slot, 0, size);
                for (step = 0; step < 12; step++)
                {
                    int which = random.Next(2);
                    var writer = writers[which];
                    switch (random.Next(12))
                    {
                        case 0:
                            if (writer.Marker is not null)
                            { await _coordinator.ReleaseSavepointAsync(writer.Context, writer.Marker); }
                            writer.Marker = await _coordinator.CreateSavepointAsync(writer.Context);
                            writer.Saved = new(writer.Changes);
                            break;
                        case 1 when writer.Marker is not null:
                            await _coordinator.RollbackToSavepointAsync(writer.Context, writer.Marker);
                            writer.Changes = new(writer.Saved);
                            break;
                        case 2:
                            await _indexes.PruneAsync(_coordinator.PruneBound);
                            break;
                        case 3:
                            await FinishAsync(writer, random.Next(2) == 0);
                            writers[which] = await BeginAsync();
                            break;
                        default:
                            slot = random.Next(slots);
                            // A transaction keeps its locks across a savepoint rollback
                            // and a failed statement. Never schedule a wait on this thread.
                            if (writers[1 - which].Locked.Contains(slot)) { break; }
                            int action = random.Next(6);
                            await ChangeAsync(writer, slot, action, size);
                            if (action is 1 or 2) { await ChangeAsync(writer, slot, action, size); }
                            break;
                    }
                    if (step % 3 == 2)
                    {
                        await CheckAsync(frozen.Snapshot, original);
                        foreach (var open in writers) { await CheckAsync(open.Context.Snapshot, View(open)); }
                    }
                }

                bool crash = history % 40 == 19;
                if (crash)
                {
                    // Leave at least one chain with a self-deleted intermediate step.
                    if (writers[0].Locked.Count == 0) { (writers[0], writers[1]) = (writers[1], writers[0]); }
                    int owned = writers[0].Locked.FirstOrDefault();
                    await ChangeAsync(writers[0], owned, 0, size);
                    await ChangeAsync(writers[0], owned, 0, size);
                }
                else
                {
                    await _coordinator.CommitAsync(frozen);
                    foreach (var writer in writers) { await FinishAsync(writer, random.Next(3) != 0); }
                }
                if (crash || history % 40 == 39) { await ReopenAsync(crash); }
                var reader = await _coordinator.BeginAsync(IsolationLevel.Snapshot);
                await CheckAsync(reader.Snapshot, _committed);
                await _coordinator.CommitAsync(reader);
                if (history % 10 == 9) { await _indexes.PruneAsync(_coordinator.PruneBound); }
            }
        }
        catch (Exception failure)
        {
            throw new InvalidOperationException($"Seed {seed}, history {history}, step {step}", failure);
        }
        finally { await CloseAsync(); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Undo distinguishes steps across a savepoint and a move away and back")]
    public async Task Rollback_RowMovesAndStepReuse_ShouldUndoOnlyTheSuffix()
    {
        await OpenAsync(null);
        try
        {
            var original = await BeginAsync();
            await ChangeAsync(original, 0, 0, 98);
            await FinishAsync(original, true);
            var writer = await BeginAsync();
            await ChangeAsync(writer, 0, 0, 98);
            await ChangeAsync(writer, 0, 0, 98);
            var first = View(writer);
            var marker = await _coordinator.CreateSavepointAsync(writer.Context);
            await ChangeAsync(writer, 0, 0, 98);
            await ChangeAsync(writer, 0, 0, 98);
            await _coordinator.RollbackToSavepointAsync(writer.Context, marker);
            writer.Changes[0] = first[0];
            await CheckAsync(writer.Context.Snapshot, first);
            foreach (int action in new[] { 0, 1, 1, 0 }) { await ChangeAsync(writer, 0, action, 98); }
            writer.Changes[0]!.Version.Step.ShouldBe(5U);
            await CheckAsync(writer.Context.Snapshot, View(writer));
            await FinishAsync(writer, false);
            var reader = await BeginAsync();
            await CheckAsync(reader.Context.Snapshot, _committed);
            await FinishAsync(reader, true);
            foreach (var tree in new[] { _rows, _secondary })
            {
                BTreeShape.Read(_storage, tree.RootPageId).LeafCounts.Sum().ShouldBe(1);
                var binding = BTreeEntryUndo.Create(tree);
                binding.Equals(BTreeEntryUndo.Create(tree)).ShouldBeTrue();
                binding.GetHashCode().ShouldBe(BTreeEntryUndo.Create(tree).GetHashCode());
                binding.Equals(BTreeRecordVersionIndex.Create(tree)).ShouldBeFalse();
            }
        }
        finally { await CloseAsync(); }
    }

    private async Task<Writer> BeginAsync() => new(await _coordinator.BeginAsync(IsolationLevel.ReadCommitted));

    private async Task FinishAsync(Writer writer, bool commit)
    {
        if (!commit) { await _coordinator.RollbackAsync(writer.Context); return; }
        await _coordinator.CommitAsync(writer.Context);
        foreach (var (slot, row) in writer.Changes) { _committed[slot] = row; }
    }

    private Row?[] View(Writer writer)
    {
        var rows = _committed.ToArray();
        foreach (var (slot, row) in writer.Changes) { rows[slot] = row; }
        return rows;
    }

    private async Task ChangeAsync(Writer writer, int slot, int action, int size)
    {
        var context = writer.Context;
        var seq = context.Sequence;
        var prior = writer.Changes.GetValueOrDefault(slot, _committed[slot]);
        ulong number = prior?.Number ?? ++_number;
        int key = prior?.Key ?? slot * 2;
        int column = prior?.Column ?? slot % 2;
        if (action == 1) { key ^= 1; }
        if (action == 2) { column ^= 1; }
        uint step = prior?.Version.Writer == seq ? prior.Version.Step + 1 : 0;
        var bytes = new byte[size];
        new Random((int)(number + seq.Value + step)).NextBytes(bytes);
        bytes[0] = (byte)column;
        var next = action == 3 && prior is not null ? null : new Row(number, key, column, new(seq, step), bytes);
        await _coordinator.LockManager.AcquireAsync(seq, LockResource.Entry(77, number), LockMode.Exclusive);
        writer.Locked.Add(slot);
        if (prior is not null && prior.Key != next?.Key) { await LockKeyAsync(prior.Key); }
        if (next is not null && next.Key != prior?.Key) { await LockKeyAsync(next.Key); }

        try
        {
            await _coordinator.ApplyStatementAsync<int>(context, async _ =>
            {
                await EditAsync(_rows, prior?.Key, next?.Key, bytes);
                if (action == 4) { throw new IOException("Simulated statement failure"); }
                await EditAsync(_secondary, prior?.Column, next?.Column, IndexKey.FromInt64(key).Encoded);
                return 0;
            });
            action.ShouldNotBe(4);
            writer.Changes[slot] = next;
        }
        catch (IOException exception) when (action == 4 && exception.Message == "Simulated statement failure") { }

        async ValueTask LockKeyAsync(int value)
            => await _coordinator.LockManager.AcquireAsync(seq, LockResource.Entry(1, IndexKey.FromInt64(value).Hash()), LockMode.Exclusive);

        async ValueTask EditAsync(BTreeIndex tree, int? oldValue, int? newValue, ReadOnlyMemory<byte> payload)
        {
            var binding = BTreeEntryUndo.Create(tree);
            var ledger = _coordinator.VersionStore;
            if (oldValue.HasValue)
            {
                var oldKey = IndexKey.FromInt64(oldValue.Value);
                tree.TryReadLive(oldKey.Encoded.Span, number, out var live).ShouldBeTrue();
                live.Version.ShouldBe(prior!.Version);
                var old = oldValue == newValue
                    ? await tree.ReplaceAsync(context, oldKey, number, step, payload)
                    : await tree.DeleteAsync(context, oldKey, number);
                old.ShouldBe(prior.Version);
                binding.RecordDeleted(ledger, oldKey, number, prior.Version, seq);
            }
            if (newValue.HasValue)
            {
                var newKey = IndexKey.FromInt64(newValue.Value);
                if (oldValue != newValue) { await tree.InsertAsync(context, newKey, number, step, payload, context.Snapshot); }
                binding.RecordCreated(ledger, newKey, number, next!.Version);
            }
        }
    }

    private async Task CheckAsync(TransactionSnapshot snapshot, Row?[] state)
    {
        var rows = state.OfType<Row>().ToArray();
        for (int key = 0; key < slots * 2; key++)
        {
            var encoded = IndexKey.FromInt64(key).Encoded.Span;
            var expected = state[key / 2];
            bool found = expected?.Key == key;
            _rows.TryReadVisible(snapshot, encoded, out var entry).ShouldBe(found);
            _rows.TryReadVisible(snapshot, encoded, expected?.Number ?? 0, out var exact).ShouldBe(found);
            if (!found) { continue; }
            CheckEntry(entry, expected!);
            CheckEntry(exact, expected!);
            _secondary.TryReadVisible(snapshot, IndexKey.FromInt64(expected!.Column).Encoded.Span,
                expected.Number, out var second).ShouldBeTrue();
            second.Version.ShouldBe(expected.Version);
            second.Payload.Span.SequenceEqual(encoded).ShouldBeTrue();
            _rows.TryReadVisible(snapshot, second.Payload.Span, second.EntryReference, out var resolved).ShouldBeTrue();
            CheckEntry(resolved, expected);
        }
        foreach (bool reverse in new[] { false, true })
        {
            await ScanAsync(_rows, rows.OrderBy(r => r.Key), reverse);
            await ScanAsync(_secondary, rows.OrderBy(r => r.Column).ThenBy(r => r.Number), reverse);
        }

        static void CheckEntry(BTreeEntry entry, Row expected)
        {
            entry.EntryReference.ShouldBe(expected.Number);
            entry.Version.ShouldBe(expected.Version);
            entry.Payload.Span.SequenceEqual(expected.Data).ShouldBeTrue();
        }

        async Task ScanAsync(BTreeIndex tree, IEnumerable<Row> ordered, bool reverse)
        {
            await using var cursor = tree.OpenCursor(snapshot, IndexKeyRange.All, reverse, versions: true);
            foreach (var row in reverse ? ordered.Reverse() : ordered)
            {
                (await cursor.MoveNextAsync()).ShouldBeTrue();
                cursor.CurrentKey.ShouldBe(IndexKey.FromInt64(tree == _rows ? row.Key : row.Column));
                cursor.CurrentEntryReference.ShouldBe(row.Number);
                cursor.CurrentVersion.ShouldBe(row.Version);
                var payload = tree == _rows ? row.Data.AsMemory() : IndexKey.FromInt64(row.Key).Encoded;
                cursor.CurrentPayload.Span.SequenceEqual(payload.Span).ShouldBeTrue();
            }
            (await cursor.MoveNextAsync()).ShouldBeFalse();
        }
    }

    private async Task OpenAsync(IReadOnlyList<BTreeIndexRegistration>? registrations)
    {
        _storage = new UndoIndexTestStorage(_data, _journal, registrations is not null);
        _coordinator = new TransactionCoordinator(_storage, _storage.Log, _storage.Records);
        _indexes = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = _storage,
            TransactionSource = context => _coordinator.TryGetStorageTransaction(context, out var b) ? b : throw new InvalidOperationException(),
            LockManager = _coordinator.LockManager,
            PruneBound = () => _coordinator.PruneBound,
            ExistingIndexes = registrations ?? [],
        });
        if (registrations is null)
        {
            var setup = await _coordinator.BeginAsync(IsolationLevel.Snapshot);
            await _coordinator.ApplyStatementAsync<int>(setup, async _ =>
            {
                _rows = await _indexes.CreateIndexAsync(setup, 1, new("rows", IsUnique: true));
                _secondary = await _indexes.CreateIndexAsync(setup, 2, new("column"));
                return 0;
            });
            await _coordinator.CommitAsync(setup);
        }
        else
        {
            _indexes.TryGetIndex(1, "rows", out _rows!).ShouldBeTrue();
            _indexes.TryGetIndex(2, "column", out _secondary!).ShouldBeTrue();
            var plan = _coordinator.AnalyzeAndScrub();
            using var purge = _storage.BeginTransaction();
            await _indexes.PurgeWritersAsync(purge, plan.Aborted);
            purge.Commit();
            _coordinator.CompleteRecovery();
        }
    }

    private async Task ReopenAsync(bool crash)
    {
        var registrations = _indexes.ExportRegistrations();
        if (crash) { _storage.Journal.FlushDurable(); }
        else { _coordinator.Checkpoint(); }
        // Capture before disposal can undo unfinished writers.
        var data = new MemoryStream();
        var journal = new MemoryStream();
        _data.WriteTo(data);
        _journal.WriteTo(journal);
        await CloseAsync();
        _data = data;
        _journal = journal;
        await OpenAsync(registrations);
    }

    private async Task CloseAsync()
    {
        await _coordinator.DisposeAsync();
        _storage.Dispose();
    }
}
