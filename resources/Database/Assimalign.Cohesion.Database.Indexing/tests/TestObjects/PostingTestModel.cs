using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

internal static class PostingTestModel
{
    internal const ulong Owner = 77;
    internal const string Name = "terms";

    internal static async Task<(PostingIndexManager Manager, PostingIndex Index)> CreateAsync(IndexTestHarness harness)
    {
        var manager = PostingIndexManager.Create(harness.IndexManager);
        var creator = await harness.BeginAsync();
        var index = await manager.CreateIndexAsync(creator, Owner, Name);
        await harness.CommitAsync(creator);
        return (manager, index);
    }

    internal static PostingIndex Attach(IndexTestHarness harness, IReadOnlyList<PostingIndexRegistration> registrations)
    {
        var manager = PostingIndexManager.Create(harness.IndexManager, registrations);
        manager.TryGetIndex(Owner, Name, out var index).ShouldBeTrue();
        return index;
    }

    internal static TransactionSnapshot View(ulong owner = 0, ulong next = ulong.MaxValue, params ulong[] active)
        => new(new(owner), default, new(next), active.Select(value => new TransactionSequence(value)));

    internal static PostingTerm Term(int term, byte[]? payload = null)
        => new(IndexKey.FromInt64(term), payload ?? []);

    internal static async Task<List<ulong>> ReferencesAsync(PostingIndex index, TransactionSnapshot snapshot, IndexKey key, ulong start = 0)
    {
        await using var cursor = index.OpenCursor(snapshot, key, start);
        var references = new List<ulong>();
        while (await cursor.MoveNextAsync())
        {
            if (references.Count > 0) { cursor.CurrentEntryReference.ShouldBeGreaterThan(references[^1]); }
            references.Add(cursor.CurrentEntryReference);
        }
        return references;
    }
}
