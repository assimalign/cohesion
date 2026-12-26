using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Graph.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage.Tests;

/// <summary>
/// The trees that lead from an identity to its element, and what open reads of them.
/// </summary>
public sealed class GraphStoreDirectoryTests
{
    private static readonly IReadOnlyDictionary<string, object?> _empty = new Dictionary<string, object?>();

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Directory: random writes, savepoints, rollbacks, crashes and purges over many pages match a model")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Mutate_ManyElements_ShouldMatchTheModel(int seed)
    {
        // Arrange: enough elements for a root over several leaves in both trees.
        var random = new Random(seed);
        await using var state = await DirectoryImage.CreateAsync();
        var model = new SortedDictionary<ulong, DirectoryImage.Element>();
        var arrange = await state.BeginAsync();
        for (int i = 0; i < 2_000; i++) { await InsertAsync(model, arrange); }
        await state.Coordinator.CommitAsync(arrange);

        for (int round = 0; round < 25; round++)
        {
            // Act: a transaction with a savepoint, beside a reader of the state before it.
            var pinned = await state.BeginAsync();
            var writer = await state.BeginAsync();
            var proposed = new SortedDictionary<ulong, DirectoryImage.Element>(model);
            await ChangeAsync(proposed, writer);
            if (random.Next(4) == 0) { await CrashAsync(); }
            var savepoint = await state.Coordinator.CreateSavepointAsync(writer);
            var discarded = new SortedDictionary<ulong, DirectoryImage.Element>(proposed);
            await ChangeAsync(discarded, writer);
            if (random.Next(2) == 0) { await state.Coordinator.RollbackToSavepointAsync(writer, savepoint); }
            else { proposed = discarded; }
            Verify(state.Store, proposed, writer.Snapshot);
            if (random.Next(3) == 0) { await state.Coordinator.RollbackAsync(writer); }
            else
            {
                await state.Coordinator.CommitAsync(writer);
                Verify(state.Store, model, pinned.Snapshot);
                model = proposed;
            }
            await state.Coordinator.RollbackAsync(pinned);
            if (random.Next(6) == 0) { await state.ReopenAsync(); }

            // Assert: after a purge the trees name each current record once and nothing else.
            await state.PurgeAsync();
            var reader = await state.BeginAsync();
            Verify(state.Store, model, reader.Snapshot);
            await state.Coordinator.RollbackAsync(reader);
            state.VerifyDirectory();
        }

        async Task InsertAsync(IDictionary<ulong, DirectoryImage.Element> elements, TransactionContext context)
        {
            ulong id = (ulong)state.Storage.ReserveTransactionSequence();
            var nodes = elements.Count < 20 || random.Next(3) != 0 ? null : elements.Where(element => element.Value.Source == 0).Select(element => element.Key).ToArray();
            var element = nodes is null ? new DirectoryImage.Element(0, 0, random.Next())
                : new(nodes[random.Next(nodes.Length)], nodes[random.Next(nodes.Length)], random.Next());
            elements.Add(id, element);
            if (nodes is null) { await state.Store.CreateNodeAsync(new(id, ["N"], element.Properties), TestLabelIds.All, context); }
            else { await state.Store.CreateRelationshipAsync(new(id, element.Source, element.Target, "R", element.Properties), DirectoryImage.TypeId, context); }
        }

        async Task ChangeAsync(SortedDictionary<ulong, DirectoryImage.Element> elements, TransactionContext context)
        {
            // One of several rounds deletes most of a range, which empties whole leaves.
            ulong[] ids = [.. elements.Keys];
            if (random.Next(5) == 0)
            {
                int start = random.Next(ids.Length / 2);
                foreach (ulong id in ids[start..(start + ids.Length / 3)]) { await DeleteAsync(id); }
                return;
            }
            for (int i = random.Next(5, 40); i > 0; i--)
            {
                ulong id = ids[random.Next(ids.Length)];
                int action = random.Next(4);
                if (action < 2 || !elements.TryGetValue(id, out var element)) { await InsertAsync(elements, context); }
                else if (action == 2) { await DeleteAsync(id); }
                else
                {
                    elements[id] = element with { Value = random.Next() };
                    if (element.Source == 0) { await state.Store.UpdateNodeAsync(id, ["N"], elements[id].Properties, TestLabelIds.All, context); }
                    else { await state.Store.UpdateRelationshipAsync(id, elements[id].Properties, context); }
                }
            }

            async Task DeleteAsync(ulong id)
            {
                if (!elements.Remove(id, out var element)) { return; }
                if (element.Source != 0) { await state.Store.DeleteRelationshipAsync(id, context); return; }
                foreach (ulong edge in elements.Where(other => other.Value.Source == id || other.Value.Target == id).Select(other => other.Key).ToArray())
                { elements.Remove(edge); }
                await state.Store.DeleteNodeAsync(id, detach: true, context, CancellationToken.None);
            }
        }

        async Task CrashAsync()
        {
            await using var crashed = await state.CrashAsync(writeBack: random.Next(2) == 0);
            var reader = await crashed.BeginAsync();
            Verify(crashed.Store, model, reader.Snapshot);
            await crashed.Coordinator.RollbackAsync(reader);
            crashed.VerifyDirectory();
        }

        static void Verify(GraphStore store, SortedDictionary<ulong, DirectoryImage.Element> elements, TransactionSnapshot snapshot)
        {
            store.GetNodes(null, snapshot).Select(node => (node.Id, node.Properties["v"]))
                .ShouldBe(elements.Where(element => element.Value.Source == 0).Select(element => (element.Key, (object?)element.Value.Value)));
            foreach (var (id, element) in elements.Where(element => element.Value.Source != 0))
            {
                var found = store.FindRelationship(id, snapshot)!.Value;
                (found.SourceId, found.TargetId, found.Properties["v"]).ShouldBe((element.Source, element.Target, (object?)element.Value));
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Directory: a graph without one of its trees is refused before and at open")]
    [InlineData(GraphLockNamespaces.Nodes)]
    [InlineData(GraphLockNamespaces.Labels)]
    [InlineData(GraphLockNamespaces.Relationships)]
    [InlineData(GraphLockNamespaces.RelationshipTypes)]
    [InlineData(GraphLockNamespaces.Adjacency)]
    [InlineData(0UL)]
    public async Task Open_MissingTree_ShouldRefuse(ulong missing)
    {
        // Arrange: zero loses all of them.
        await using var state = await DirectoryImage.CreateAsync();
        var writer = await state.BeginAsync();
        await state.Store.CreateNodeAsync(new((ulong)state.Storage.ReserveTransactionSequence(), [], _empty), TestLabelIds.All, writer);
        await state.Coordinator.CommitAsync(writer);
        var lost = new List<(PageId Page, int Slot)>();
        using (var registrations = state.Storage.GetUnitIterator(1))
        {
            while (registrations.MoveNext())
            {
                ulong id = BinaryPrimitives.ReadUInt64LittleEndian(registrations.Current.Data.Span[18..]);
                if (missing == 0 || id == missing) { lost.Add((registrations.Current.PageId, registrations.Current.SlotIndex)); }
            }
        }
        lost.Count.ShouldBe(missing == 0 ? 5 : 1);
        using (var bracket = state.Storage.BeginTransaction())
        {
            foreach (var (page, slot) in lost) { state.Storage.DeleteEntry(bracket, page, slot); }
            bracket.Commit();
        }

        // Act and assert
        Should.Throw<StorageCorruptionException>(() => GraphStore.EnsureIndexFormat(state.Storage));
        Should.Throw<StorageCorruptionException>(() => GraphStore.Open(state.Storage, state.Coordinator));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Directory: a first node that fails leaves an empty graph for readers and for open")]
    public async Task CreateNodeAsync_FirstNodeFails_ShouldLeaveNoTree()
    {
        // Arrange
        await using var state = await DirectoryImage.CreateAsync();
        var writer = await state.BeginAsync();
        ulong id = (ulong)state.Storage.ReserveTransactionSequence();
        int registrations = 0;
        state.Store.BeforeIndexRegistrationInsert = () => { if (++registrations == 3) { throw new IOException("injected"); } };
        // The rollback has freed the pages of the trees here, and the store still knows the trees.
        var found = new List<int>();
        state.Store.AfterIndexRegistrationsCleared = () => found.Add(
            state.Store.GetNodes(null, writer.Snapshot).Count + (state.Store.FindNode(id, writer.Snapshot) is null ? 0 : 1));

        // Act
        await Should.ThrowAsync<IOException>(async () => await state.Store.CreateNodeAsync(new(id, [], _empty), TestLabelIds.All, writer));
        state.Store.BeforeIndexRegistrationInsert = null;
        state.Store.AfterIndexRegistrationsCleared = null;

        // Assert
        found.ShouldBe([0]);
        state.Store.GetNodes(null, writer.Snapshot).ShouldBeEmpty();
        state.Registrations().ShouldBe(0);
        await state.Store.CreateNodeAsync(new(id, [], _empty), TestLabelIds.All, writer);
        await state.Coordinator.CommitAsync(writer);
        await state.ReopenAsync();
        var reader = await state.BeginAsync();
        state.Store.GetNodes(null, reader.Snapshot).ShouldHaveSingleItem().Id.ShouldBe(id);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Directory: the trees outlive a first transaction that does not commit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateNodeAsync_FirstWriterDoesNotCommit_ShouldKeepTheTrees(bool crash)
    {
        // Arrange
        await using var state = await DirectoryImage.CreateAsync();
        var first = await state.BeginAsync();
        ulong lost = (ulong)state.Storage.ReserveTransactionSequence();
        await state.Store.CreateNodeAsync(new(lost, ["N"], _empty), TestLabelIds.All, first);

        // Act
        await using var crashed = crash ? await state.CrashAsync(writeBack: true) : null;
        await state.Coordinator.RollbackAsync(first);

        // Assert
        var actual = crashed ?? state;
        actual.Registrations().ShouldBe(5);
        var writer = await actual.BeginAsync();
        actual.Store.GetNodes(null, writer.Snapshot).ShouldBeEmpty();
        ulong kept = (ulong)actual.Storage.ReserveTransactionSequence();
        await actual.Store.CreateNodeAsync(new(kept, ["N"], _empty), TestLabelIds.All, writer);
        await actual.Coordinator.CommitAsync(writer);
        await actual.ReopenAsync();
        var reader = await actual.BeginAsync();
        actual.Store.GetNodes(null, reader.Snapshot).ShouldHaveSingleItem().Id.ShouldBe(kept);
        actual.Store.GetNodes("N", reader.Snapshot).ShouldHaveSingleItem().Id.ShouldBe(kept);
        actual.Store.FindNode(lost, reader.Snapshot).ShouldBeNull();
        await actual.Coordinator.RollbackAsync(reader);
        await actual.PurgeAsync();
        actual.VerifyDirectory();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Directory: open allocates the same for a graph ten times as large and reads one record per name")]
    public async Task Open_TenTimesTheGraph_ShouldAllocateTheSame()
    {
        // Arrange and act
        var (small, smallRead) = await MeasureAsync(1_000);
        var (large, largeRead) = await MeasureAsync(10_000);

        // Assert: the few more bytes are handles of the pages that lead to the first posting.
        large.ShouldBeLessThan(small + 2_048);
        smallRead.ShouldBe(1);
        largeRead.ShouldBe(1);

        static async Task<(long Bytes, long Read)> MeasureAsync(int count)
        {
            await using var state = await DirectoryImage.CreateAsync();
            var writer = await state.BeginAsync();
            for (int i = 0; i < count; i++)
            { await state.Store.CreateNodeAsync(new((ulong)state.Storage.ReserveTransactionSequence(), ["N"], new Dictionary<string, object?> { ["v"] = i }), TestLabelIds.All, writer); }
            await state.Coordinator.CommitAsync(writer);
            long bytes = long.MaxValue, read = 0;
            for (int round = 0; round < 5; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var store = GraphStore.Open(state.Storage, state.Coordinator);
                bytes = Math.Min(bytes, GC.GetAllocatedBytesForCurrentThread() - before);
                read = store.NodeRecordsDecoded;
            }
            return (bytes, read);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Directory: a damaged element does not stop open and fails where it is read")]
    public async Task Open_DamagedElement_ShouldFailWhereItIsRead()
    {
        // Arrange: the second node loses its kind.
        await using var state = await DirectoryImage.CreateAsync();
        var writer = await state.BeginAsync();
        ulong first = (ulong)state.Storage.ReserveTransactionSequence(), second = (ulong)state.Storage.ReserveTransactionSequence();
        foreach (ulong id in new[] { first, second }) { await state.Store.CreateNodeAsync(new(id, ["N"], _empty), TestLabelIds.All, writer); }
        await state.Coordinator.CommitAsync(writer);
        PageId page;
        int slot;
        using (var elements = state.Storage.GetUnitIterator(GraphStore.ElementsOwner))
        {
            elements.MoveNext().ShouldBeTrue();
            elements.MoveNext().ShouldBeTrue();
            (page, slot) = (elements.Current.PageId, elements.Current.SlotIndex);
            byte[] bytes = elements.Current.Data.ToArray();
            bytes[16] = 9;
            using var bracket = state.Storage.BeginTransaction();
            state.Storage.UpdateEntry(bracket, page, slot, bytes);
            bracket.Commit();
        }

        // Act
        await state.ReopenAsync();

        // Assert
        var reader = await state.BeginAsync();
        state.Store.FindNode(first, reader.Snapshot)!.Value.Id.ShouldBe(first);
        var failure = Should.Throw<StorageCorruptionException>(() => state.Store.FindNode(second, reader.Snapshot));
        (failure.PageId, failure.SlotIndex).ShouldBe((page, slot));
        Should.Throw<StorageCorruptionException>(() => state.Store.GetNodes(null, reader.Snapshot));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Directory: open refuses an element among the index definitions")]
    public async Task Open_ElementAmongDefinitions_ShouldRefuse()
    {
        // Arrange
        await using var state = await DirectoryImage.CreateAsync();
        var writer = await state.BeginAsync();
        await state.Store.CreateNodeAsync(new((ulong)state.Storage.ReserveTransactionSequence(), [], _empty), TestLabelIds.All, writer);
        await state.Coordinator.CommitAsync(writer);
        byte[] element;
        using (var elements = state.Storage.GetUnitIterator(GraphStore.ElementsOwner))
        {
            elements.MoveNext().ShouldBeTrue();
            element = elements.Current.Data.ToArray();
        }
        PageId page;
        using (var bracket = state.Storage.BeginTransaction())
        {
            page = state.Storage.InsertOwned(bracket, GraphStore.DefinitionsOwner, element).PageId;
            bracket.Commit();
        }

        // Act
        var failure = await Should.ThrowAsync<StorageCorruptionException>(state.ReopenAsync);

        // Assert
        failure.PageId.ShouldBe(page);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Directory: a snapshot does not see a newer version in the slot that its entry names")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindNode_SlotHoldsANewerVersion_ShouldFindNothing(bool scan)
    {
        // Arrange: a released snapshot no longer pins the slot, so a page that purge emptied can hold another version.
        await using var state = await DirectoryImage.CreateAsync();
        ulong id = (ulong)state.Storage.ReserveTransactionSequence();
        var writer = await state.BeginAsync();
        await state.Store.CreateNodeAsync(new(id, [], _empty), TestLabelIds.All, writer);
        await state.Coordinator.CommitAsync(writer);
        var released = await state.BeginAsync();
        var snapshot = released.Snapshot;
        await state.Coordinator.RollbackAsync(released);
        state.Store.FindNode(id, snapshot).ShouldNotBeNull();
        var newer = await state.BeginAsync();
        await state.Coordinator.CommitAsync(newer);
        using (var elements = state.Storage.GetUnitIterator(GraphStore.ElementsOwner))
        using (var bracket = state.Storage.BeginTransaction())
        {
            elements.MoveNext().ShouldBeTrue();
            byte[] bytes = elements.Current.Data.ToArray();
            RecordVersionStamp.WriteWriter(bytes, newer.Sequence);
            state.Storage.UpdateEntry(bracket, elements.Current.PageId, elements.Current.SlotIndex, bytes);
            bracket.Commit();
        }

        // Act
        var found = scan ? state.Store.GetNodes(null, snapshot).Count : state.Store.FindNode(id, snapshot) is null ? 0 : 1;

        // Assert
        found.ShouldBe(0);
        var reader = await state.BeginAsync();
        state.Store.FindNode(id, reader.Snapshot).ShouldNotBeNull();
        await state.Coordinator.RollbackAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Directory: open names a label from the first live record and skips postings without one")]
    public async Task Open_LabelsOfLiveAndDeletedNodes_ShouldNameTheLiveOnes()
    {
        // Arrange: New loses its first node, M all of its nodes, and Person comes after both. The crash
        // leaves M a posting without a record, because its writer did not commit.
        await using var state = await DirectoryImage.CreateAsync();
        var writer = await state.BeginAsync();
        string[] names = ["N", "New", "M", "Person"];
        var ids = names.ToDictionary(name => name, _ => new List<ulong>());
        foreach (string name in names)
        {
            for (int i = 0; i < 3; i++)
            {
                ulong id = (ulong)state.Storage.ReserveTransactionSequence();
                ids[name].Add(id);
                await state.Store.CreateNodeAsync(new(id, [name], _empty), TestLabelIds.All, writer);
            }
        }
        await state.Coordinator.CommitAsync(writer);
        writer = await state.BeginAsync();
        await state.Store.DeleteNodeAsync(ids["New"][0], false, writer, CancellationToken.None);
        foreach (ulong id in ids["M"]) { await state.Store.DeleteNodeAsync(id, false, writer, CancellationToken.None); }
        await state.Coordinator.CommitAsync(writer);
        writer = await state.BeginAsync();
        await state.Store.CreateNodeAsync(new((ulong)state.Storage.ReserveTransactionSequence(), ["M"], _empty), TestLabelIds.All, writer);

        // Act
        await state.ReopenAsync();

        // Assert: recovery removes the lost posting and names the three labels again.
        state.Store.NodeRecordsDecoded.ShouldBe(6);
        var reader = await state.BeginAsync();
        state.Store.GetNodes("N", reader.Snapshot).Count.ShouldBe(3);
        state.Store.GetNodes("New", reader.Snapshot).Select(node => node.Id).ShouldBe(ids["New"].Skip(1), ignoreOrder: true);
        state.Store.GetNodes("M", reader.Snapshot).ShouldBeEmpty();
        state.Store.GetNodes("Person", reader.Snapshot).Count.ShouldBe(3);
        state.Store.EstimateLabelCount("New").ShouldBe(2);
        state.Store.EstimateLabelCount("M").ShouldBe(0);
    }
}
