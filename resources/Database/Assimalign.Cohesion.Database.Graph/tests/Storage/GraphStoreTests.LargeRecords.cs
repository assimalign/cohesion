using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage.Tests;

public sealed partial class GraphStoreTests
{
    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - A node with 10,000 labels and a 1 MB property survives a crash and frees its pages")]
    public async Task CreateNodeAsync_ManyLabelsAndLargeValue_ShouldSurviveRestartAndFreeItsPages()
    {
        // Arrange
        var labels = Enumerable.Range(0, 10_000).ToDictionary(i => $"Label{i:D5}", _ => Guid.NewGuid());
        var properties = new Dictionary<string, object?>
        {
            ["text"] = string.Concat(Enumerable.Range(0, 125_000).Select(i => $"{i:D7},")),
            ["name"] = "Ada",
            ["empty"] = null,
        };
        var data = new MemoryStream();
        var journal = new MemoryStream();
        using var storage = GraphStorage.Create(data, journal, new MemoryStream(), "large");
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        var store = GraphStore.Open(storage, coordinator);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        ulong id = (ulong)storage.ReserveTransactionSequence();

        // Act: the copies are taken without a checkpoint, so the journal alone holds the node.
        await store.CreateNodeAsync(new(id, [.. labels.Keys], properties), labels, writer);
        await coordinator.CommitAsync(writer);
        storage.WriteAheadJournal.Flush();
        await using var image = await GraphStoreImage.OpenAsync(data.ToArray(), journal.ToArray());
        var reader = await image.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var node = image.Store.FindNode(id, reader.Snapshot)!.Value;
        var labeled = image.Store.GetNodes("Label09999", reader.Snapshot);
        int pages = image.Storage.GetOwnerPages(GraphStore.OverflowOwner).Count;
        await image.Coordinator.RollbackAsync(reader);
        var delete = await image.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await image.Store.DeleteNodeAsync(id, false, delete);
        await image.Coordinator.CommitAsync(delete);
        image.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);

        // Assert: 1,000,000 bytes of text and 270,000 bytes of labels fill 124 and 33 chunks, and
        // the two rests share a page.
        node.Labels.ShouldBe(labels.Keys);
        node.Properties.ShouldBe(properties, ignoreOrder: true);
        labeled.ShouldHaveSingleItem().Id.ShouldBe(id);
        pages.ShouldBe(124 + 33 + 1);
        image.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - An update writes only the large part that changed")]
    [InlineData("small", 0)]
    [InlineData("labels", 2)]
    [InlineData("text", 3)]
    [InlineData("vector", 8)]
    [InlineData("remove", 0)]
    public async Task UpdateNodeAsync_BesideLargeParts_ShouldNotWriteTheOthers(string change, int written)
    {
        // Arrange
        await using var fixture = new Fixture();
        var labels = LongLabels(5, 2500);
        string[] first = [.. labels.Keys.Take(4)];
        var properties = new Dictionary<string, object?> { ["text"] = new string('t', 20_000), ["v"] = Embedding(16_000, 1), ["n"] = 1L };
        var seed = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        await fixture.Store.CreateNodeAsync(new(id, first, properties), labels, seed);
        await fixture.Coordinator.CommitAsync(seed);
        var old = await fixture.Begin();
        var chunks = Chunks(fixture.Storage);
        chunks.Count.ShouldBe(2 + 3 + 8);

        // Act
        var next = new Dictionary<string, object?>(properties);
        switch (change)
        {
            case "small": next["n"] = 2L; break;
            case "text": next["text"] = new string('u', 20_000); break;
            case "vector": next["v"] = Embedding(16_000, 2); break;
            case "remove": next.Remove("v"); break;
        }
        string[] kept = change == "labels" ? [.. labels.Keys.Skip(1)] : first;
        var writer = await fixture.Begin();
        await fixture.Store.UpdateNodeAsync(id, kept, next, labels, writer);
        await fixture.Coordinator.CommitAsync(writer);
        var after = Chunks(fixture.Storage);

        // Assert: the untouched chunks keep their places, and both versions read whole.
        after.Count.ShouldBe(chunks.Count + written);
        after.IsSupersetOf(chunks).ShouldBeTrue();
        fixture.Store.FindNode(id, old.Snapshot)!.Value.Properties.ShouldBe(properties, ignoreOrder: true);
        var reader = await fixture.Begin();
        var node = fixture.Store.FindNode(id, reader.Snapshot)!.Value;
        node.Labels.ShouldBe(kept);
        node.Properties.ShouldBe(next, ignoreOrder: true);
        await fixture.Coordinator.RollbackAsync(reader);
        await fixture.Coordinator.RollbackAsync(old);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        Chunks(fixture.Storage).Count.ShouldBe(chunks.Count - (change == "remove" ? 8 : 0));
        await ShouldFreeEverythingAsync(fixture, id);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - A savepoint restores the shared chains that a later update replaced")]
    public async Task RollbackToSavepointAsync_SharedChains_ShouldRestoreThem()
    {
        // Arrange: the first update shares both chains with the committed version.
        await using var fixture = new Fixture();
        var labels = LongLabels(4, 2500);
        var original = new Dictionary<string, object?> { ["text"] = new string('t', 20_000), ["n"] = 1L };
        var seed = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        await fixture.Store.CreateNodeAsync(new(id, [.. labels.Keys], original), labels, seed);
        await fixture.Coordinator.CommitAsync(seed);
        var chunks = Chunks(fixture.Storage);
        var shared = new Dictionary<string, object?>(original) { ["n"] = 2L };
        var writer = await fixture.Begin();
        await fixture.Store.UpdateNodeAsync(id, [.. labels.Keys], shared, labels, writer);
        var savepoint = await fixture.Coordinator.CreateSavepointAsync(writer);

        // Act
        await fixture.Store.UpdateNodeAsync(id, [], new Dictionary<string, object?> { ["text"] = new string('u', 30_000) }, labels, writer);
        await fixture.Store.DeleteNodeAsync(id, false, writer);
        await fixture.Coordinator.RollbackToSavepointAsync(writer, savepoint);

        // Assert
        Chunks(fixture.Storage).ShouldBe(chunks, ignoreOrder: true);
        fixture.Store.FindNode(id, writer.Snapshot)!.Value.Properties.ShouldBe(shared, ignoreOrder: true);
        await fixture.Coordinator.RollbackAsync(writer);
        var reader = await fixture.Begin();
        var node = fixture.Store.FindNode(id, reader.Snapshot)!.Value;
        node.Labels.ShouldBe(labels.Keys);
        node.Properties.ShouldBe(original, ignoreOrder: true);
        await fixture.Coordinator.RollbackAsync(reader);
        await ShouldFreeEverythingAsync(fixture, id);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Large values past 64 leave with the property map, equal values keep a chain each")]
    public async Task UpdateNodeAsync_ManyLargeValues_ShouldBoundThePointers()
    {
        // Arrange: ten contents, so most values equal others.
        await using var fixture = new Fixture();
        var properties = Enumerable.Range(0, 100).ToDictionary(i => $"p{i:D3}", i => (object?)new string((char)('a' + i % 10), 2000 + i % 10));
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();

        // Act
        await fixture.Store.CreateNodeAsync(new(id, [], properties), TestLabelIds.All, writer);
        int created = Chunks(fixture.Storage).Count;
        var next = new Dictionary<string, object?>(properties) { ["p000"] = 1L, ["p001"] = new string('z', 2001) };
        await fixture.Store.UpdateNodeAsync(id, [], next, TestLabelIds.All, writer);
        await fixture.Coordinator.CommitAsync(writer);

        // Assert: 64 values of one chunk and a map with the other 36.
        created.ShouldBe(64 + 10);
        using (var roots = fixture.Storage.GetUnitIterator(2))
        {
            roots.MoveNext().ShouldBeTrue();
            roots.Current.Data.Span[^1].ShouldBe((byte)65);
        }
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        var reader = await fixture.Begin();
        fixture.Store.FindNode(id, reader.Snapshot)!.Value.Properties.ShouldBe(next, ignoreOrder: true);
        await fixture.Coordinator.RollbackAsync(reader);
        await ShouldFreeEverythingAsync(fixture, id);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - A larger value takes the place of a smaller one that has its own chain")]
    public async Task UpdateNodeAsync_LargerValuePastTheBound_ShouldNotLeaveWithThePropertyMap()
    {
        // Arrange: 64 of 70 values have a chain and the map keeps six of them in two chunks.
        await using var fixture = new Fixture();
        var properties = Enumerable.Range(0, 70).ToDictionary(i => $"p{i:D3}", i => (object?)new string((char)('a' + i % 26), 2000));
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        await fixture.Store.CreateNodeAsync(new(id, [], properties), TestLabelIds.All, writer);
        int created = Chunks(fixture.Storage).Count;

        // Act
        properties["z"] = new string('z', 40_000);
        await fixture.Store.UpdateNodeAsync(id, [], properties, TestLabelIds.All, writer);
        int added = Chunks(fixture.Storage).Count;
        properties["n"] = 1L;
        await fixture.Store.UpdateNodeAsync(id, [], properties, TestLabelIds.All, writer);
        int changed = Chunks(fixture.Storage).Count;
        await fixture.Coordinator.CommitAsync(writer);

        // Assert: the value of five chunks is written once, and only the map is written again.
        created.ShouldBe(64 + 2);
        added.ShouldBe(created + 5 + 2);
        changed.ShouldBe(added + 2);
        var reader = await fixture.Begin();
        fixture.Store.FindNode(id, reader.Snapshot)!.Value.Properties.ShouldBe(properties, ignoreOrder: true);
        await fixture.Coordinator.RollbackAsync(reader);
        await ShouldFreeEverythingAsync(fixture, id);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - The 65th large value and the 4,047th byte of names are the first to leave differently")]
    [InlineData("values", 64, 64)]
    [InlineData("values", 65, 65)]
    [InlineData("labels", 4046, 1)]
    [InlineData("labels", 4047, 1)]
    [InlineData("type", 4046, 1)]
    [InlineData("type", 4047, 1)]
    public async Task CreateAsync_PartBounds_ShouldMoveTheExpectedParts(string part, int size, int chains)
    {
        // Arrange: five small values of about 5,000 bytes that never leave by themselves.
        await using var fixture = new Fixture();
        var properties = Enumerable.Range(0, 5).ToDictionary(i => $"small{i}", i => (object?)new string((char)('a' + i), 1000));
        for (int i = 0; part == "values" && i < size; i++) { properties[$"large{i}"] = new string((char)('a' + i % 26), 1100); }
        // The count, or nothing for a type, then a two-byte length and for a label its identity.
        string name = new('N', Math.Max(1, size - (part == "labels" ? 4 + 2 + 16 : 2)));
        var names = new Dictionary<string, Guid> { [name] = Guid.NewGuid() };
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence(), edge = (ulong)fixture.Storage.ReserveTransactionSequence();

        // Act
        await fixture.Store.CreateNodeAsync(new(id, part == "labels" ? [name] : [], part == "type" ? _empty : properties), names, writer);
        if (part == "type") { await fixture.Store.CreateRelationshipAsync(new(edge, id, id, name, properties), names[name], writer); }
        await fixture.Coordinator.CommitAsync(writer);

        // Assert
        byte[] root = [];
        using (var roots = fixture.Storage.GetUnitIterator(2))
        {
            while (roots.MoveNext()) { if (roots.Current.Data.Span[16] > GraphRecordCodec.OverflowFlag) { root = roots.Current.Data.ToArray(); } }
        }
        root[^1].ShouldBe((byte)chains);
        if (part != "values") { (part == "type" ? root[66] == 0 : root[37] >= 128).ShouldBe(size == 4047); }
        root.Length.ShouldBeLessThanOrEqualTo(SlottedPage.MaxRecordSize);
        var reader = await fixture.Begin();
        (part == "type" ? fixture.Store.FindRelationship(edge, reader.Snapshot)!.Value.Properties : fixture.Store.FindNode(id, reader.Snapshot)!.Value.Properties)
            .ShouldBe(properties, ignoreOrder: true);
        await fixture.Coordinator.RollbackAsync(reader);
        await ShouldFreeEverythingAsync(fixture, id);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - A root that ends at the record limit keeps its next value, and one byte more moves it")]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public async Task CreateNodeAsync_RootAtTheRecordLimit_ShouldMoveTheNextValueOnlyPastIt(int excess, int chains)
    {
        // Arrange: a tag and an index stand where the largest value was. Its pointer and the count follow the map.
        await using var fixture = new Fixture();
        var properties = Enumerable.Range(0, 5).ToDictionary(i => $"small{i}", i => (object?)new string((char)('a' + i), 1000));
        properties["large"] = new string('l', 5000);
        properties["next"] = new string('n', 2000);
        properties["last"] = new string('z', 900);
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        int length = GraphRecordCodec.Encode(new GraphRecord(1, id, new(id, [], properties), LabelIds: []), writer.Sequence).Length;
        int root = length - (1 + 2 + 5000) + 2 + 28 + 1;
        properties["last"] = new string('z', 900 + SlottedPage.MaxRecordSize + excess - root);

        // Act
        await fixture.Store.CreateNodeAsync(new(id, [], properties), TestLabelIds.All, writer);
        await fixture.Coordinator.CommitAsync(writer);

        // Assert
        Chunks(fixture.Storage).Count.ShouldBe(chains);
        var reader = await fixture.Begin();
        fixture.Store.FindNode(id, reader.Snapshot)!.Value.Properties.ShouldBe(properties, ignoreOrder: true);
        await fixture.Coordinator.RollbackAsync(reader);
        await ShouldFreeEverythingAsync(fixture, id);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Long names stay in the record when the largest value makes room for them")]
    public async Task CreateNodeAsync_LongNamesBesideALargeValue_ShouldMoveTheValueOnly()
    {
        // Arrange: 6,000 bytes of names and a value of 3,000 bytes pass one record only together.
        await using var fixture = new Fixture();
        var labels = LongLabels(10, 600 - 2 - 16);
        var properties = Properties("text", new string('t', 3000));
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();

        // Act
        await fixture.Store.CreateNodeAsync(new(id, [.. labels.Keys], properties), labels, writer);
        await fixture.Coordinator.CommitAsync(writer);

        // Assert: the value fills one chunk, and the names would be a second one.
        Chunks(fixture.Storage).Count.ShouldBe(1);
        var reader = await fixture.Begin();
        var node = fixture.Store.FindNode(id, reader.Snapshot)!.Value;
        node.Labels.ShouldBe(labels.Keys);
        node.Properties.ShouldBe(properties);
        await fixture.Coordinator.RollbackAsync(reader);
        await ShouldFreeEverythingAsync(fixture, id);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - An index build reads the property it names beside a large value")]
    [InlineData("p1")]
    [InlineData("p2")]
    [InlineData("p4")]
    public async Task CreateIndexAsync_PropertyOfALargeRecord_ShouldIndexItsValue(string property)
    {
        // Arrange: every name has the same length.
        await using var fixture = new Fixture();
        var properties = new Dictionary<string, object?> { ["p1"] = "first", ["p2"] = "second", ["p3"] = new string('t', 9000), ["p4"] = "last" };
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        await fixture.Store.CreateNodeAsync(new(id, ["N"], properties), TestLabelIds.All, writer);

        // Act
        await fixture.Store.CreateIndexAsync("N", property, writer);
        await fixture.Coordinator.CommitAsync(writer);

        // Assert
        var reader = await fixture.Begin();
        (await fixture.Store.SearchIndexAsync("N", property, properties[property]!, reader.Snapshot)).ShouldHaveSingleItem().Id.ShouldBe(id);
        await fixture.Coordinator.RollbackAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - An index definition past one record is refused and leaves no index")]
    public async Task CreateIndexAsync_DefinitionPastOneRecord_ShouldThrow()
    {
        // Arrange
        await using var fixture = new Fixture();
        var writer = await fixture.Begin();
        string label = new('l', 5000), property = new('p', 4000);

        // Act
        var failure = await Should.ThrowAsync<GraphElementTooLargeException>(async () => await fixture.Store.CreateIndexAsync(label, property, writer));

        // Assert
        failure.Message.ShouldStartWith("A property index definition's label and property key encode to");
        fixture.Store.GetIndexIdentities(writer.Snapshot).ShouldBeEmpty();
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
        await fixture.Store.CreateIndexAsync(label, "p", writer);
        fixture.Store.GetIndexIdentities(writer.Snapshot).ShouldHaveSingleItem().Property.ShouldBe("p");
        await fixture.Coordinator.CommitAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - An element of exactly 16 MiB is stored and one byte more is refused")]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CreateNodeAsync_LogicalLimit_ShouldRefuseTheNextByte(int excess)
    {
        // Arrange: 34 bytes of header, two counts, a name of two bytes, a tag and a length of four bytes.
        await using var fixture = new Fixture();
        string text = new('x', GraphRecordCodec.MaxLogicalSize - 34 - 8 - 2 - 1 - 4 + excess);
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();

        // Act and assert
        if (excess != 0)
        {
            await Should.ThrowAsync<GraphElementTooLargeException>(CreateAsync);
            fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
            await fixture.Coordinator.RollbackAsync(writer);
            return;
        }
        await CreateAsync();
        ((string)fixture.Store.FindNode(id, writer.Snapshot)!.Value.Properties["t"]!).Equals(text, StringComparison.Ordinal).ShouldBeTrue();
        await fixture.Coordinator.CommitAsync(writer);
        await ShouldFreeEverythingAsync(fixture, id);

        async Task CreateAsync() => await fixture.Store.CreateNodeAsync(new(id, [], Properties("t", text)), TestLabelIds.All, writer);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - A purge between updates keeps each chain for every snapshot that reads it")]
    public async Task RunVersionPurgePass_ChainOfSeveralVersions_ShouldKeepItForEverySnapshot()
    {
        // Arrange: the text lives in the first two versions, the vector in the last three.
        await using var fixture = new Fixture();
        var labels = LongLabels(4, 2500);
        string text = new('t', 20_000);
        var vector = Embedding(16_000, 1);
        Dictionary<string, object?>[] versions =
        [
            new() { ["text"] = text },
            new() { ["text"] = text, ["v"] = vector },
            new() { ["text"] = new string('u', 20_000), ["v"] = vector },
            new() { ["v"] = vector },
        ];
        var pins = new List<TransactionContext>();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();

        // Act
        for (int i = 0; i < versions.Length; i++)
        {
            var writer = await fixture.Begin();
            string[] names = [.. labels.Keys.Take(i < 2 ? 4 : 1)];
            if (i == 0) { await fixture.Store.CreateNodeAsync(new(id, names, versions[i]), labels, writer); }
            else { await fixture.Store.UpdateNodeAsync(id, names, versions[i], labels, writer); }
            await fixture.Coordinator.CommitAsync(writer);
            pins.Add(await fixture.Begin());
            Verify();
        }

        // Assert: the oldest snapshot always ends first.
        for (int first = 0; first < versions.Length; first++)
        {
            await fixture.Coordinator.RollbackAsync(pins[first]);
            pins[first] = null!;
            Verify();
        }
        Chunks(fixture.Storage).Count.ShouldBe(8);
        await ShouldFreeEverythingAsync(fixture, id);

        void Verify()
        {
            fixture.Coordinator.RunVersionPurgePass(default);
            for (int i = 0; i < pins.Count; i++)
            {
                if (pins[i] is not { } pin) { continue; }
                var node = fixture.Store.FindNode(id, pin.Snapshot)!.Value;
                node.Labels.ShouldBe(labels.Keys.Take(i < 2 ? 4 : 1));
                node.Properties.ShouldBe(versions[i], ignoreOrder: true);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Readers beside a writer and a purge see one version of every part")]
    public async Task FindNode_ConcurrentUpdatesAndPurges_ShouldReadOneVersion()
    {
        // Arrange: three versions in a row share the text, and the number tells which text belongs to it.
        await using var fixture = new Fixture();
        var labels = LongLabels(4, 2500);
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        var seed = await fixture.Begin();
        await fixture.Store.CreateNodeAsync(new(id, [.. labels.Keys], Version(0)), labels, seed);
        await fixture.Coordinator.CommitAsync(seed);
        bool written = false;

        // Act
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            int reads = 0;
            while (!Volatile.Read(ref written) || reads == 0)
            {
                var reader = await fixture.Begin();
                for (int i = 0; i < 3; i++, reads++)
                {
                    var node = fixture.Store.FindNode(id, reader.Snapshot)!.Value;
                    node.Labels.Count.ShouldBe(4);
                    ((string)node.Properties["text"]!).Equals((string)Version((long)node.Properties["n"]!)["text"]!, StringComparison.Ordinal).ShouldBeTrue();
                }
                await fixture.Coordinator.RollbackAsync(reader);
            }
            return reads;
        })).ToArray();
        var purger = Task.Run(() => { while (!Volatile.Read(ref written)) { fixture.Coordinator.RunVersionPurgePass(default); } });
        for (int i = 1; i <= 300 && readers.All(reader => !reader.IsFaulted); i++)
        {
            var writer = await fixture.Begin();
            await fixture.Store.UpdateNodeAsync(id, [.. labels.Keys], Version(i), labels, writer);
            if (i % 10 == 9) { await fixture.Coordinator.RollbackAsync(writer); }
            else { await fixture.Coordinator.CommitAsync(writer); }
        }
        Volatile.Write(ref written, true);

        // Assert
        (await Task.WhenAll(readers)).ShouldAllBe(reads => reads > 0);
        await purger;
        fixture.Coordinator.RunVersionPurgePass(default);
        Chunks(fixture.Storage).Count.ShouldBe(2 + 3);
        await ShouldFreeEverythingAsync(fixture, id);

        static Dictionary<string, object?> Version(long number)
            => new() { ["n"] = number, ["text"] = new string((char)('a' + number / 3 % 26), 20_000) };
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - A lookup of text that no node can hold finds nothing")]
    [InlineData("\uD800", "")]
    [InlineData("", "\uD800")]
    [InlineData("", "\uDC00")]
    public async Task SearchIndexAsync_LoneSurrogate_ShouldFindNothing(string start, string end)
    {
        // Arrange: the replacement character is what the key encoding makes of half a pair.
        await using var fixture = new Fixture();
        string body = new('x', start.Length == 0 && end == "\uDC00" ? 337 : 5);
        var writer = await fixture.Begin();
        foreach (string text in new[] { "\uFFFD" + body, body + "\uFFFD", body, body + "\U0001F600" })
        {
            await fixture.Store.CreateNodeAsync(new((ulong)fixture.Storage.ReserveTransactionSequence(), ["N"], Properties("p", text)), TestLabelIds.All, writer);
        }
        await fixture.Store.CreateIndexAsync("N", "p", writer);

        // Act
        var lone = await fixture.Store.SearchIndexAsync("N", "p", start + body + end, writer.Snapshot);
        var replaced = await fixture.Store.SearchIndexAsync("N", "p", start.Length == 0 ? body + "\uFFFD" : "\uFFFD" + body, writer.Snapshot);

        // Assert
        lone.ShouldBeEmpty();
        replaced.Count.ShouldBe(1);
        await fixture.Coordinator.RollbackAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - A relationship keeps a long type and large properties through updates")]
    public async Task UpdateRelationshipAsync_LongTypeAndValues_ShouldShareWhatStays()
    {
        // Arrange
        await using var fixture = new Fixture();
        string type = new('T', 9000);
        var properties = new Dictionary<string, object?> { ["text"] = new string('t', 9000), ["n"] = 1L };
        var writer = await fixture.Begin();
        ulong node = (ulong)fixture.Storage.ReserveTransactionSequence(), edge = (ulong)fixture.Storage.ReserveTransactionSequence();
        var typeId = Guid.NewGuid();
        await fixture.Store.CreateNodeAsync(new(node, [], _empty), TestLabelIds.All, writer);
        await fixture.Store.CreateRelationshipAsync(new(edge, node, node, type, properties), typeId, writer);
        await fixture.Coordinator.CommitAsync(writer);
        var chunks = Chunks(fixture.Storage);

        // Act
        properties["n"] = 2L;
        writer = await fixture.Begin();
        await fixture.Store.UpdateRelationshipAsync(edge, properties, writer);
        await fixture.Coordinator.CommitAsync(writer);

        // Assert
        chunks.Count.ShouldBe(2 + 2);
        Chunks(fixture.Storage).ShouldBe(chunks, ignoreOrder: true);
        var reader = await fixture.Begin();
        foreach (var found in new[]
        {
            fixture.Store.FindRelationship(edge, reader.Snapshot)!.Value,
            (await fixture.Store.GetIncidentAsync(node, GraphIncidentDirection.Outgoing, [typeId], reader.Snapshot, default).SingleAsync()),
        })
        {
            found.Type.ShouldBe(type);
            found.SourceId.ShouldBe(node);
            found.Properties.ShouldBe(properties, ignoreOrder: true);
        }
        await fixture.Coordinator.RollbackAsync(reader);
        await ShouldFreeEverythingAsync(fixture, node);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Random large updates, savepoints, rollbacks, crashes and purges match a model and lose no chunk")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Mutate_RandomLargeRecords_ShouldMatchTheModel(int seed)
    {
        // Arrange: relationships start and end at one node that never changes.
        var random = new Random(seed);
        var labels = LongLabels(12, 1000);
        var types = new Dictionary<string, Guid> { ["T"] = Guid.NewGuid(), [new string('T', 9000)] = Guid.NewGuid() };
        var data = new MemoryStream();
        var journal = new MemoryStream();
        var storage = GraphStorage.Create(data, journal, new MemoryStream(), "random");
        var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        var store = GraphStore.Open(storage, coordinator);
        IAsyncDisposable? image = null;
        ulong hub = (ulong)storage.ReserveTransactionSequence();
        var arrange = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await store.CreateNodeAsync(new(hub, [], _empty), labels, arrange);
        await coordinator.CommitAsync(arrange);
        var model = new Dictionary<ulong, StoredElement>();
        try
        {
            for (int round = 0; round < 60; round++)
            {
                // Act: a transaction of a few writes with a savepoint in it.
                var pinned = await coordinator.BeginAsync(IsolationLevel.Snapshot);
                var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
                var proposed = new Dictionary<ulong, StoredElement>(model);
                await ChangeAsync(proposed, writer);
                await CrashAsync();
                var savepoint = await coordinator.CreateSavepointAsync(writer);
                var discarded = new Dictionary<ulong, StoredElement>(proposed);
                await ChangeAsync(discarded, writer);
                if (random.Next(2) == 0) { await coordinator.RollbackToSavepointAsync(writer, savepoint); }
                else { proposed = discarded; }
                await CrashAsync();
                await ChangeAsync(proposed, writer);
                Verify(store, proposed, writer);
                Verify(store, model, pinned);
                if (random.Next(3) == 0) { await coordinator.RollbackAsync(writer); }
                else
                {
                    await coordinator.CommitAsync(writer);
                    Verify(store, model, pinned);
                    model = proposed;
                }
                await coordinator.RollbackAsync(pinned);

                // Assert: after a purge each chunk belongs to exactly one chain of one current version.
                if (random.Next(3) == 0)
                {
                    coordinator.RunVersionPurgePass(default);
                    VerifyChunks(storage);
                }
                if (random.Next(10) == 0)
                {
                    storage.WriteAheadJournal.Flush();
                    var next = await GraphStoreImage.OpenAsync(data.ToArray(), journal.ToArray());
                    (data, journal) = (next.Data, next.Journal);
                    await CloseAsync();
                    (image, storage, coordinator, store) = (next, next.Storage, next.Coordinator, next.Store);
                    VerifyChunks(storage);
                }
                var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
                Verify(store, model, reader);
                await coordinator.RollbackAsync(reader);
            }
        }
        finally { await CloseAsync(); }

        async Task ChangeAsync(Dictionary<ulong, StoredElement> state, TransactionContext context)
        {
            for (int i = random.Next(1, 4); i > 0; i--)
            {
                if (state.Count < 5 || random.Next(6) == 0)
                {
                    ulong created = (ulong)storage.ReserveTransactionSequence();
                    var properties = new Dictionary<string, object?>();
                    for (int k = random.Next(1, 5); k > 0; k--) { properties[$"p{random.Next(8)}"] = Value(); }
                    string? type = random.Next(3) == 0 ? types.Keys.ElementAt(random.Next(2)) : null;
                    state[created] = new(type, type is null ? Pick() : [], properties);
                    if (type is null) { await store.CreateNodeAsync(new(created, state[created].Labels, properties), labels, context); }
                    else { await store.CreateRelationshipAsync(new(created, hub, hub, type, properties), types[type], context); }
                    continue;
                }
                ulong id = state.Keys.Order().ElementAt(random.Next(state.Count));
                var element = state[id];
                if (state.Count > 7)
                {
                    state.Remove(id);
                    if (element.Type is null) { await store.DeleteNodeAsync(id, false, context); }
                    else { await store.DeleteRelationshipAsync(id, context); }
                    continue;
                }
                var names = element.Labels;
                var values = new Dictionary<string, object?>(element.Properties);
                switch (random.Next(4))
                {
                    case 0 when element.Type is null: names = Pick(); break;
                    case 1: values.Remove($"p{random.Next(8)}"); break;
                    default: values[$"p{random.Next(8)}"] = Value(); break;
                }
                state[id] = new(element.Type, names, values);
                if (element.Type is null) { await store.UpdateNodeAsync(id, names, values, labels, context); }
                else { await store.UpdateRelationshipAsync(id, values, context); }
            }
        }

        // A crash inside the transaction, with or without its pages in the data file, keeps the committed state.
        async Task CrashAsync()
        {
            if (random.Next(8) != 0) { return; }
            storage.WriteAheadJournal.Flush();
            if (random.Next(2) == 0) { storage.WriteBackDirtyPages(int.MaxValue); }
            await using var crashed = await GraphStoreImage.OpenAsync(data.ToArray(), journal.ToArray());
            var reader = await crashed.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            Verify(crashed.Store, model, reader);
            await crashed.Coordinator.RollbackAsync(reader);
            VerifyChunks(crashed.Storage);
        }

        string[] Pick() => [.. labels.Keys.Where(_ => random.Next(2) == 0)];

        object? Value() => random.Next(8) switch
        {
            0 => (long)random.Next(100),
            1 => null,
            2 => Embedding(random.Next(1, 3000), random.Next(3)),
            3 => new string((char)('a' + random.Next(3)), 1019 + random.Next(4)),
            4 => new string('m', random.Next(3) * 4023 + 4000),
            5 => new string((char)('a' + random.Next(3)), 40_000),
            _ => new string((char)('a' + random.Next(26)), random.Next(1000)),
        };

        void Verify(GraphStore actual, Dictionary<ulong, StoredElement> state, TransactionContext context)
        {
            var nodes = state.Where(element => element.Value.Type is null).ToDictionary();
            actual.GetNodes(null, context.Snapshot).Select(node => node.Id).ShouldBe(nodes.Keys.Append(hub), ignoreOrder: true);
            foreach (var (id, expected) in state)
            {
                if (expected.Type is not null)
                {
                    var relationship = actual.FindRelationship(id, context.Snapshot)!.Value;
                    relationship.Type.ShouldBe(expected.Type);
                    relationship.Properties.ShouldBe(expected.Properties, ignoreOrder: true);
                    continue;
                }
                var node = actual.FindNode(id, context.Snapshot)!.Value;
                node.Labels.ShouldBe(expected.Labels);
                node.Properties.ShouldBe(expected.Properties, ignoreOrder: true);
            }
            string label = labels.Keys.ElementAt(random.Next(labels.Count)), type = types.Keys.ElementAt(random.Next(2));
            actual.GetNodes(label, context.Snapshot).Select(node => node.Id)
                .ShouldBe(nodes.Where(node => node.Value.Labels.Contains(label)).Select(node => node.Key), ignoreOrder: true);
            actual.ScanRelationshipTypes([type], context.Snapshot, default).Select(relationship => relationship.Id)
                .ShouldBe(state.Where(element => element.Value.Type == type).Select(element => element.Key), ignoreOrder: true);
        }

        static void VerifyChunks(GraphStorage storage)
        {
            var expected = new HashSet<ulong>();
            using (var roots = storage.GetUnitIterator(2))
            {
                while (roots.MoveNext())
                {
                    var root = roots.Current.Data.Span;
                    if (root[16] < GraphRecordCodec.OverflowFlag) { continue; }
                    for (int i = root[^1]; i > 0; i--)
                    {
                        var pointer = root[^(1 + i * 28)..];
                        ulong next = BitConverter.ToUInt64(pointer[4..]);
                        for (int left = BitConverter.ToInt32(pointer); left > 0; left -= GraphStore.ChunkCapacity)
                        {
                            expected.Add(next).ShouldBeTrue();
                            var (page, slot) = GraphStorage.UnpackLocation(next);
                            next = BitConverter.ToUInt64(storage.ReadEntry(page, slot).Span[38..]);
                        }
                    }
                }
            }
            Chunks(storage).ShouldBe(expected, ignoreOrder: true);
        }

        async Task CloseAsync()
        {
            if (image is not null) { await image.DisposeAsync(); return; }
            await coordinator.DisposeAsync();
            storage.Dispose();
        }
    }

    // A node, or a relationship when it has a type.
    private sealed record StoredElement(string? Type, string[] Labels, Dictionary<string, object?> Properties);

    private static HashSet<ulong> Chunks(GraphStorage storage)
    {
        var chunks = new HashSet<ulong>();
        using var records = storage.GetUnitIterator(GraphStore.OverflowOwner);
        while (records.MoveNext()) { chunks.Add(GraphStorage.PackLocation(records.Current.PageId, records.Current.SlotIndex)); }
        return chunks;
    }

    private static async Task ShouldFreeEverythingAsync(Fixture fixture, ulong id)
    {
        var delete = await fixture.Begin();
        await fixture.Store.DeleteNodeAsync(id, true, delete);
        await fixture.Coordinator.CommitAsync(delete);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
    }
}
