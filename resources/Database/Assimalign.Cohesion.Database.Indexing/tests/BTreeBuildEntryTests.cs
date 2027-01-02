using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeBuildEntryTests
{
    private const int rows = 20;
    private const ulong owner = 5;

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Builds copy each key and payload")]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(10)]
    public async Task BulkBuild_ReusedBuffers_ShouldMatchInsertedVersions(int batch)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var built = await CreateAsync(harness);
        await using var reference = new IndexTestHarness();
        var inserted = await CreateAsync(reference);
        using (var bracket = reference.Storage.BeginTransaction())
        {
            foreach (var entry in Entries())
            {
                await inserted.InsertVersionAsync(bracket, entry.Key, entry.EntryReference,
                    entry.Version.Writer, entry.Deleter, entry.Version.Step, entry.Payload);
            }
            bracket.Commit();
        }

        // Act
        if (batch == 0) { built.BulkBuild(Entries()).ToArray(); }
        else
        {
            int processed = 0;
            int batches = 0;
            foreach (var part in built.BulkBuild(Entries(), batch, CancellationToken.None))
            {
                batches++;
                part.Count.ShouldBe(Math.Min(batch, rows * 3 - processed));
                BTreeShape.Read(harness.Storage, built.RootPageId).LeafCounts.ShouldBe([0]);
                using var bracket = harness.Storage.BeginTransaction();
                part.Write(bracket);
                bracket.Commit();
                processed += part.Count;
            }
            processed.ShouldBe(rows * 3);
            batches.ShouldBe((rows * 3 + batch - 1) / batch);
        }

        // Assert
        var shape = BTreeShape.Read(harness.Storage, built.RootPageId);
        shape.Height.ShouldBeGreaterThan(2);
        shape.PageCount.ShouldBe(harness.Storage.GetOwnerIndexPageCount(owner));
        shape.LeafCounts.Sum().ShouldBe(rows * 3);
        await using var expected = inserted.OpenVersionCursor(IndexKeyRange.All);
        await using var actual = built.OpenVersionCursor(IndexKeyRange.All);
        while (await expected.MoveNextAsync())
        {
            (await actual.MoveNextAsync()).ShouldBeTrue();
            actual.CurrentKey.ShouldBe(expected.CurrentKey);
            actual.CurrentEntryReference.ShouldBe(expected.CurrentEntryReference);
            actual.CurrentVersion.ShouldBe(expected.CurrentVersion);
            actual.CurrentDeleter.ShouldBe(expected.CurrentDeleter);
            actual.CurrentPayload.ToArray().ShouldBe(expected.CurrentPayload.ToArray());
        }
        (await actual.MoveNextAsync()).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Pruning finds built tombstones")]
    public async Task PruneAsync_NoLaterDeletes_ShouldRemoveOnlySafeVersions()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var tree = await CreateAsync(harness);
        tree.BulkBuild(Entries()).ToArray();

        // Act
        long before = await harness.IndexManager.PruneAsync(new(7));
        int remaining = BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.Sum();
        long after = await harness.IndexManager.PruneAsync(new(8));

        // Assert
        before.ShouldBe(rows);
        remaining.ShouldBe(rows * 2);
        after.ShouldBe(rows);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.Sum().ShouldBe(rows);
        await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All);
        foreach (var entry in Entries().Where(entry => entry.Deleter == TransactionSequence.None))
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentKey.ShouldBe(entry.Key);
            cursor.CurrentVersion.ShouldBe(entry.Version);
            cursor.CurrentDeleter.ShouldBe(TransactionSequence.None);
            cursor.CurrentPayload.ToArray().ShouldBe(entry.Payload.ToArray());
        }
        (await cursor.MoveNextAsync()).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Oversize entries stop installation")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BulkBuild_OversizeAfterBatch_ShouldFailLikeInsertAndStayEmpty(bool longKey)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var tree = await CreateAsync(harness);
        var bytes = new byte[BTreeIndex.MaxKeyLength + (longKey ? 1 : 0)];
        bytes[0] = 255;
        int size = longKey ? 0 : BTreeIndex.MaxPayloadLength(bytes.Length) + 1;
        var entry = new BTreeBuildEntry(new(bytes), 1, new(new(5), 1), default, new byte[size]);
        using var bracket = harness.Storage.BeginTransaction();
        var expected = await Should.ThrowAsync<IndexException>(async () =>
            await tree.InsertVersionAsync(bracket, entry.Key, entry.EntryReference,
                entry.Version.Writer, entry.Deleter, entry.Version.Step, entry.Payload));
        bracket.Rollback();

        // Act
        var failure = Should.Throw<IndexException>(() =>
            tree.BulkBuild(Entries().Append(entry)).ToArray());

        // Assert
        failure.Message.ShouldBe(expected.Message);
        harness.Storage.GetOwnerIndexPageCount(owner).ShouldBeGreaterThan(1);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.ShouldBe([0]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A crash hides uninstalled batches")]
    public async Task Recovery_CrashBetweenBatches_ShouldKeepTheEmptyRoot()
    {
        // Arrange
        var point = new CrashPoint();
        var data = new CrashSimulationStream(true, point, "data");
        var journal = new CrashSimulationStream(false, point, "journal");
        await using var harness = new IndexTestHarness(data, journal);
        var tree = await CreateAsync(harness);
        var registrations = harness.IndexManager.ExportRegistrations();
        harness.Storage.Checkpoint();
        using var batches = tree.BulkBuild(Entries()).GetEnumerator();
        batches.MoveNext().ShouldBeTrue();
        harness.Storage.ConfirmPendingCommits(1);

        // Act
        await using var recovered = IndexTestHarness.Reopen(
            data.CaptureDurable(), journal.CaptureDurable(), registrations);

        // Assert
        recovered.IndexManager.TryGetIndex(owner, "built", out var reopened).ShouldBeTrue();
        recovered.Storage.GetOwnerIndexPageCount(owner).ShouldBeGreaterThan(1);
        BTreeShape.Read(recovered.Storage, reopened.RootPageId).LeafCounts.ShouldBe([0]);
    }

    private static async Task<BTreeIndex> CreateAsync(IndexTestHarness harness)
    {
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, owner, new("built"));
        await harness.CommitAsync(setup);
        return index;
    }

    private static IEnumerable<BTreeBuildEntry> Entries()
    {
        var key = new byte[BTreeIndex.MaxKeyLength];
        var payload = new byte[BTreeIndex.MaxPayloadLength(key.Length)];
        for (byte row = 1; row <= rows; row++)
        {
            key[^1] = row;
            yield return new(new(key), row, new(new(3), 0), new(3));
            payload[0] = row;
            yield return new(new(key), row, new(new(3), 1), new(7), payload.AsMemory(0, 1));
            Array.Fill(payload, (byte)(255 - row));
            yield return new(new(key), row, new(new(7), uint.MaxValue), default, payload);
            Array.Clear(payload);
        }
    }
}
