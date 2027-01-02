using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Checks page commits against a history of independent clients and a live reader.
/// Row versions need a writer stamp. Catalog records have a zero stamp so no logical
/// undo can conceal a mistake in the physical commit.
/// </summary>
public sealed class TransactionPageCommitModelTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - CommitAsync: Should recover whole transactions across seeded client histories")]
    [InlineData(2265)]
    [InlineData(20489)]
    [InlineData(81073)]
    public async Task CommitAsync_InterleavedClients_ShouldRecoverAllConfirmedChangesAndNoPartialCommitAsync(int seed)
    {
        // Arrange a reproducible schedule. Each step picks one of four open transactions.
        var random = new Random(seed);
        var confirmed = new List<Entry>();
        (byte[] Data, byte[] Journal)? image = null;
        int id = 0;
        for (int round = 0; round < 8; round++)
        {
            string at = $"seed {seed}, power loss {round}";
            var point = new CrashPoint
            {
                CountFlushes = true,
                SectorSeed = round % 4 < 2 ? null : random.Next()
            };
            using var storage = new UndoTestStorage(image: image, point: point);
            await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
            var clients = new Client[4];
            for (int i = 0; i < clients.Length; i++)
            {
                clients[i] = new Client(await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None));
            }

            // Act. Give each operation a unique payload so a duplicate or a stray
            // record cannot stand in for another client's missing work.
            for (int step = 0; step < 100; step++)
            {
                int index = random.Next(clients.Length);
                var client = clients[index];
                var context = client.Context;
                switch (random.Next(12))
                {
                    case < 4:
                        client.Pending.Add(new Entry(++id, context.Sequence));
                        await InsertRowAsync(coordinator, storage, context, id, CancellationToken.None);
                        continue;
                    case 4:
                        var mark = await coordinator.CreateSavepointAsync(context, CancellationToken.None);
                        await InsertRowAsync(coordinator, storage, context, ++id, CancellationToken.None);
                        if (random.Next(2) == 0)
                        {
                            await coordinator.RollbackToSavepointAsync(context, mark, CancellationToken.None);
                        }
                        else { client.Pending.Add(new Entry(id, context.Sequence)); }
                        await coordinator.ReleaseSavepointAsync(context, mark, CancellationToken.None);
                        continue;
                    case 5:
                        coordinator.Checkpoint(CancellationToken.None);
                        continue;
                    case 6:
                        await coordinator.RollbackAsync(context, CancellationToken.None);
                        break;
                    case 7:
                        bool published = false;
                        var fault = new IOException();
                        var aborted = await Should.ThrowAsync<TransactionAbortedException>(() =>
                            coordinator.CommitAsync(context, bracket =>
                            {
                                storage.Insert(bracket, Encode(++id, TransactionSequence.None));
                                throw fault;
                            }, () => published = true, CancellationToken.None).AsTask());
                        aborted.InnerException.ShouldBeSameAs(fault, at);
                        context.State.ShouldBe(TransactionState.Faulted, at);
                        published.ShouldBeFalse(at);
                        break;
                    case 8 or 9:
                        await coordinator.CommitAsync(context, CancellationToken.None);
                        confirmed.AddRange(client.Pending);
                        break;
                    default:
                        int definition = ++id;
                        int publications = 0;
                        await coordinator.CommitAsync(context,
                            bracket => storage.Insert(bracket, Encode(definition, TransactionSequence.None)),
                            () => publications++, CancellationToken.None);
                        publications.ShouldBe(1, at);
                        confirmed.AddRange(client.Pending);
                        confirmed.Add(new Entry(definition, TransactionSequence.None));
                        break;
                }
                clients[index] = new Client(await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None));
            }

            // Keep other writers in flight. Interrupt a commit with a stamped row
            // and two catalog records on different pages. In write-through rounds
            // a lost write loses the commit, while a lost sync keeps it.
            var ending = clients[random.Next(clients.Length)];
            await InsertRowAsync(coordinator, storage, ending.Context, ++id, CancellationToken.None);
            ending.Pending.Add(new Entry(id, ending.Context.Sequence));
            int first = ++id, second = ++id;
            ending.Pending.Add(new Entry(first, TransactionSequence.None));
            ending.Pending.Add(new Entry(second, TransactionSequence.None));
            storage.Log.Flush(forceDurable: true);
            string cut = round % 2 == 0 ? "Write" : "Sync";
            point.CrashWhen = (file, operation, _, _) => file == "journal" && operation == cut;
            await Should.ThrowAsync<TransactionCommitUnconfirmedException>(() =>
                coordinator.CommitAsync(ending.Context, bracket =>
                {
                    storage.Insert(bracket, Encode(first, TransactionSequence.None));
                    storage.Insert(bracket, Encode(second, TransactionSequence.None), ownerId: 1);
                }, static () => { }, CancellationToken.None).AsTask());
            point.HasCrashed.ShouldBeTrue(at);

            // Assert the exact multiset after every recovery, then continue on that image.
            using var reopened = new UndoTestStorage(image: storage.Capture());
            await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
            var plan = recovered.AnalyzeAndScrub(CancellationToken.None);
            recovered.CompleteRecovery(CancellationToken.None);
            bool committed = plan.Committed.Contains(ending.Context.Sequence);
            if (point.SectorSeed is null) { committed.ShouldBe(cut == "Sync", at); }
            if (committed) { confirmed.AddRange(ending.Pending); }
            ReadAll(reopened).ShouldBe(confirmed.OrderBy(entry => entry.Id).ToArray(), at);
            image = reopened.Capture();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - CommitAsync: Should expose the published definition and its row together to fresh snapshots")]
    public async Task CommitAsync_ConcurrentReadCommittedSnapshots_ShouldAgreeWithPublicationAsync()
    {
        // Arrange
        const int count = 200;
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = stop.Token;
        var reader = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        var rows = new Row?[count + 1];
        int published = 0;

        // Act. A commit may race either sample. The snapshot must include everything
        // published before it, and exclude everything still unpublished after it.
        var observing = DedicatedTestTask.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                int before = Volatile.Read(ref published);
                var snapshot = reader.Snapshot;
                int after = Volatile.Read(ref published);
                if (before > 0)
                {
                    var row = await coordinator.VersionStore.GetVisibleVersionAsync(
                        0, rows[before]!.Location, snapshot, token);
                    row.HasValue.ShouldBeTrue();
                    Decode(row!.Value.Span).Id.ShouldBe(before);
                }
                if (before == count) { return; }
                if (after < count && Volatile.Read(ref rows[after + 1]) is { } next &&
                    snapshot.Maximum > next.Writer)
                {
                    snapshot.IsVisible(next.Writer).ShouldBeFalse();
                    next.Observed.TrySetResult();
                }
            }
        }, token);

        try
        {
            for (int i = 1; i <= count; i++)
            {
                var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, token);
                ulong location = await InsertRowAsync(coordinator, storage, writer, i, token);
                var row = new Row(location, writer.Sequence);
                Volatile.Write(ref rows[i], row);
                // Warm the lock-free snapshot cache with this writer active before every commit.
                await Task.WhenAny(row.Observed.Task, observing).WaitAsync(token);
                if (observing.IsCompleted) { await observing; }
                await coordinator.CommitAsync(writer,
                    bracket => storage.Insert(bracket, Encode(-i, TransactionSequence.None)),
                    () => Volatile.Write(ref published, i), token);
            }
            await observing.WaitAsync(token);
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            stop.Cancel();
            await observing;
        }

        // Assert
        published.ShouldBe(count);
        await coordinator.CommitAsync(reader, CancellationToken.None);
    }

    private static ValueTask<ulong> InsertRowAsync(TransactionCoordinator coordinator,
        UndoTestStorage storage, TransactionContext context, int id, CancellationToken cancellationToken = default)
        => coordinator.ApplyStatementAsync(context, bracket =>
        {
            var (page, slot) = storage.Insert(bracket, Encode(id, context.Sequence));
            coordinator.VersionStore.RecordCreated(context.Sequence, page, slot);
            return UndoTestStorage.Pack(page, slot);
        }, cancellationToken);

    private static byte[] Encode(int id, TransactionSequence writer)
    {
        var data = new byte[RecordVersionStamp.HeaderSize + sizeof(int)];
        RecordVersionStamp.WriteWriter(data, writer);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(RecordVersionStamp.HeaderSize), id);
        return data;
    }

    private static Entry Decode(ReadOnlySpan<byte> data)
        => new(BinaryPrimitives.ReadInt32LittleEndian(data[RecordVersionStamp.HeaderSize..]),
            RecordVersionStamp.ReadStamps(data).Writer);

    private static Entry[] ReadAll(UndoTestStorage storage)
    {
        var entries = new List<Entry>();
        using var iterator = storage.GetUnitIterator();
        while (iterator.MoveNext()) { entries.Add(Decode(iterator.Current.Data.Span)); }
        return entries.OrderBy(entry => entry.Id).ToArray();
    }

    private readonly record struct Entry(int Id, TransactionSequence Writer);

    private sealed record Client(TransactionContext Context)
    {
        internal List<Entry> Pending { get; } = [];
    }

    private sealed record Row(ulong Location, TransactionSequence Writer)
    {
        internal TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
