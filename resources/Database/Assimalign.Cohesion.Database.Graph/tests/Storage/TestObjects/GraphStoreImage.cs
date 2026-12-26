using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage.Tests.TestObjects;

/// <summary>
/// A graph store on copies of a data and a journal stream, opened as the engine opens it after a crash.
/// </summary>
internal sealed class GraphStoreImage : IAsyncDisposable
{
    private GraphStoreImage(MemoryStream data, MemoryStream journal, GraphStorage storage, TransactionCoordinator coordinator, GraphStore store)
    {
        Data = data;
        Journal = journal;
        Storage = storage;
        Coordinator = coordinator;
        Store = store;
    }

    internal MemoryStream Data { get; }
    internal MemoryStream Journal { get; }
    internal GraphStorage Storage { get; }
    internal TransactionCoordinator Coordinator { get; }
    internal GraphStore Store { get; }

    internal static async Task<GraphStoreImage> OpenAsync(byte[] data, byte[] journal)
    {
        var (pages, log) = (Copy(data), Copy(journal));
        var storage = GraphStorage.Open(pages, log, new MemoryStream());
        var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        GraphStore.EnsureIndexFormat(storage);
        var plan = coordinator.AnalyzeAndScrub();
        var store = GraphStore.Open(storage, coordinator);
        await store.RecoverIndexesAsync(plan.Aborted);
        coordinator.CompleteRecovery();
        coordinator.RunVersionPurgePass(CancellationToken.None);
        return new GraphStoreImage(pages, log, storage, coordinator, store);
    }

    public async ValueTask DisposeAsync()
    {
        await Coordinator.DisposeAsync();
        Storage.Dispose();
    }

    private static MemoryStream Copy(byte[] source)
    {
        var copy = new MemoryStream();
        copy.Write(source);
        copy.Position = 0;
        return copy;
    }
}
