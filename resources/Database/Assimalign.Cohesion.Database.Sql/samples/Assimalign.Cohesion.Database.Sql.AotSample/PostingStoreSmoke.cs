using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.AotSample;

internal static class PostingStoreSmoke
{
    internal static async Task<bool> RunAsync()
    {
        var term = new IndexKey("energy"u8.ToArray());
        PostingTerm[] terms = [new(term, new byte[] { 1, 64 })];
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        IReadOnlyList<PostingIndexRegistration> registrations;
        var reader = new TransactionSnapshot(new(50), default, new(51), []);
        using (var storage = SqlStorage.Create(data, journal, backup, "posting-smoke"))
        {
            await using var transactions = TransactionManager.Create(new LockManager(), VersionStore.CreateInMemory());
            var create = await transactions.BeginAsync();
            using var bracket = storage.BeginTransaction();
            var trees = BTreeIndexManager.Create(new BTreeIndexManagerOptions { Storage = storage, TransactionSource = _ => bracket });
            var manager = PostingIndexManager.Create(trees);
            var index = await manager.CreateIndexAsync(create, 1, "terms");
            await index.InsertAsync(create, 5, 3, terms);
            await index.InsertAsync(create, 8, 4, terms);
            bracket.Commit();
            await transactions.CommitAsync(create);
            registrations = manager.ExportRegistrations();
            await using (var before = index.OpenCursor(reader, term))
            {
                if (!await before.MoveNextAsync() || before.CurrentEntryReference != 5 ||
                    !await before.MoveNextAsync() || before.CurrentEntryReference != 8 || await before.MoveNextAsync()) { return false; }
            }
            var remove = await transactions.BeginAsync();
            using var delete = storage.BeginTransaction();
            await index.DeleteAsync(delete, remove.Snapshot, 5, terms);
            delete.Commit();
            await transactions.CommitAsync(remove);
            storage.Checkpoint();
        }

        using var reopened = SqlStorage.Open(Copy(data), Copy(journal), Copy(backup));
        var reopenedTrees = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = reopened,
            TransactionSource = _ => throw new InvalidOperationException(),
        });
        var attached = PostingIndexManager.Create(reopenedTrees, registrations);
        if (!attached.TryGetIndex(1, "terms", out var recovered)) { return false; }
        await using var cursor = recovered.OpenCursor(reader, term);
        return await cursor.MoveNextAsync() && cursor.CurrentEntryReference == 8 &&
            cursor.CurrentPayload.Span.SequenceEqual(terms[0].Payload.Span) &&
            !await cursor.MoveNextAsync() && recovered.GetCounters(term).PostingCount == 2;
    }

    private static MemoryStream Copy(MemoryStream source)
    {
        var copy = new MemoryStream();
        copy.Write(source.ToArray());
        return copy;
    }
}
