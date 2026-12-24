using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Graph.RecoveryFixture;

internal static class GraphWriteAllocations
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "TriggerWaitCompleted")]
    private static extern ref Action<TimeSpan>? AfterWait(DatabaseEngineWorker worker);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IndexMaintenanceSignal")]
    private static extern ManualResetEventSlim Signal(GraphDatabaseEngine engine);

    internal static long[] Measure(int injectedKind, int injectedBytes = 1024, bool typed = false, bool indexed = false, bool textIndexed = false, bool removeLabels = false, bool closed = false)
    {
        GraphDatabaseEngine engine;
        GraphDatabase database;
        GraphDatabaseSession session;
        while (true)
        {
            engine = GraphDatabaseEngine.Create("allocation", new()
            {
                CheckpointInterval = TimeSpan.FromHours(1), CheckpointJournalSize = 0,
                PageWriteBackInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1),
            });
            database = engine.CreateDatabaseAsync("graph", CancellationToken.None).GetAwaiter().GetResult();
            session = database.CreateSessionAsync(CancellationToken.None).GetAwaiter().GetResult();
            // The label index sorts by identity, so the order decides where an entry goes.
            if (PrepareLabelsAsync(session, removeLabels).GetAwaiter().GetResult()) { break; }
            session.DisposeAsync().GetAwaiter().GetResult();
            engine.DisposeAsync().GetAwaiter().GetResult();
        }
        var probe = Environment.GetEnvironmentVariable("T3_ALLOCATION_PROBE") == "1" ? new GraphAllocationProbe(database, textIndexed) : null;
        using var release = new ManualResetEventSlim();
        using var held = new ManualResetEventSlim();
        try
        {
            // Keep index maintenance off the apply gate throughout the measured window.
            var worker = engine.Workers.Single(worker => worker.Kind == DatabaseEngineWorkerKind.IndexMaintenance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            AfterWait(worker) = _ =>
            {
                held.Set();
                release.Wait();
            };
            do
            {
                // A wait in progress has already captured its observer.
                Signal(engine).Set();
            }
            while (!held.Wait(10, timeout.Token));
            AfterWait(worker) = null;
            if (typed || closed)
            {
                session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:Counter => {c :: INT64 NOT NULL}), (:Temporary => {id :: INT64 NOT NULL})}", cancellationToken: CancellationToken.None).GetAwaiter().GetResult();
            }
            if (closed) { session.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: CancellationToken.None).GetAwaiter().GetResult(); }
            if (indexed)
            {
                session.ExecuteAsync("CREATE INDEX counter_c FOR (n:Counter) ON (n.c)", cancellationToken: CancellationToken.None).GetAwaiter().GetResult();
                session.ExecuteAsync("CREATE INDEX temporary_id FOR (n:Temporary) ON (n.id)", cancellationToken: CancellationToken.None).GetAwaiter().GetResult();
            }
            if (textIndexed) { session.ExecuteAsync("CREATE TEXT INDEX other_body FOR (n:Other) ON (n.body)", cancellationToken: CancellationToken.None).GetAwaiter().GetResult(); }
            session.ExecuteAsync("INSERT (:Counter {c:0})", cancellationToken: CancellationToken.None).GetAwaiter().GetResult();
            string[] queries = removeLabels ? ["MATCH (a:U) REMOVE a:Extra"] : ["INSERT (:Temporary {id:1})", "MATCH (n:Counter) SET n.c=n.c+1", "MATCH (n:Temporary) DELETE n"];
            if (removeLabels)
            {
                session.ExecuteAsync("INSERT (:U:Extra)", cancellationToken: CancellationToken.None).GetAwaiter().GetResult();
            }
            var minima = removeLabels ? new[] { long.MaxValue } : new[] { long.MaxValue, long.MaxValue, long.MaxValue };
            // Label REMOVE, typed INSERT and indexed DELETE minima can occur at just one statement in
            // this window. Keep the warmed pools through that sample, including under GC
            // pressure, by reserving before warming and draining startup finalizers.
            // EndNoGCRegion verifies that the reservation held; byte ceilings, sampling
            // rounds and injected allocations are unchanged.
            bool stablePools = indexed || typed || removeLabels || closed;
            if (stablePools && !GC.TryStartNoGCRegion(268435456, 67108864))
            { throw new InvalidOperationException("Could not reserve the allocation measurement window."); }
            long windowStart = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                if (stablePools) { GC.WaitForPendingFinalizers(); }
                for (int warmup = 0; warmup < 100; warmup++) { Round(false); }
                for (int round = 0; round < 5; round++) { Round(true); }
                probe?.Complete();
            }
            finally { if (stablePools) { GC.EndNoGCRegion(); } }
            if (stablePools) { Console.WriteLine($"ALLOCATION_WINDOW|bytes={GC.GetAllocatedBytesForCurrentThread() - windowStart}|gc=none"); }
            if (!stablePools && injectedKind < 0)
            {
                long suspended = MeasureSuspendedInsertsAsync(database, session, queries, CancellationToken.None).GetAwaiter().GetResult();
                return [.. minima, suspended];
            }
            return minima;

            void Round(bool measure)
            {
                for (int i = 0; i < (measure ? 100 : 1); i++)
                {
                    for (int kind = 0; kind < queries.Length; kind++)
                    {
                        if (removeLabels)
                        { session.ExecuteAsync("MATCH (a:U) SET a:Extra", cancellationToken: CancellationToken.None).GetAwaiter().GetResult(); }
                        long before = GC.GetAllocatedBytesForCurrentThread();
                        probe?.Begin(before, measure && kind == 2);
                        if (kind == injectedKind) { GC.KeepAlive(new byte[injectedBytes]); }
                        var pending = session.ExecuteAsync(queries[kind], cancellationToken: CancellationToken.None);
                        if (!pending.IsCompletedSuccessfully) { throw new InvalidOperationException("Allocation fixture changed threads."); }
                        var result = pending.GetAwaiter().GetResult();
                        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                        probe?.End(bytes, bytes < minima[kind]);
                        if (result.AffectedCount != 1) { throw new InvalidOperationException("Allocation fixture expected one affected entity."); }
                        if (measure) { minima[kind] = Math.Min(minima[kind], bytes); }
                    }
                }
            }
        }
        finally
        {
            release.Set();
            session.DisposeAsync().GetAwaiter().GetResult();
            engine.DisposeAsync().GetAwaiter().GetResult();
        }
    }

    private static async Task<bool> PrepareLabelsAsync(GraphDatabaseSession session, bool removeLabels)
    {
        await session.ExecuteAsync("CREATE LABEL Counter", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE LABEL Temporary", cancellationToken: CancellationToken.None);
        if (removeLabels)
        {
            await session.ExecuteAsync("CREATE LABEL U", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("CREATE LABEL Extra", cancellationToken: CancellationToken.None);
        }

        Guid counter = default, temporary = default, u = default, extra = default;
        await using var labels = (DatabaseResultSet)await session.ExecuteAsync("SHOW LABELS", cancellationToken: CancellationToken.None);
        await foreach (var row in labels.GetRowsAsync(CancellationToken.None))
        {
            var id = (Guid)row.GetValue(1)!;
            switch (row.GetString(2))
            {
                case "Counter": counter = id; break;
                case "Temporary": temporary = id; break;
                case "U": u = id; break;
                case "Extra": extra = id; break;
            }
        }
        return counter.CompareTo(temporary) < 0 && (!removeLabels || (counter.CompareTo(u) < 0 && u.CompareTo(extra) < 0));
    }

    private static async Task<long> MeasureSuspendedInsertsAsync(GraphDatabase database, GraphDatabaseSession session,
        string[] queries, CancellationToken cancellationToken = default)
    {
        const int warmups = 100;
        const int samples = 500;
        long minimum = long.MaxValue;
        int suspended = 0;
        await using var holder = await database.CreateSessionAsync(cancellationToken);
        for (int i = 0; i < warmups + samples; i++)
        {
            await using var transaction = await holder.BeginTransactionAsync(cancellationToken);
            await holder.ExecuteAsync(queries[1], cancellationToken: cancellationToken);

            // The SET holds the database writer lock until commit. Include the INSERT's
            // initial async state and its continuation, which can run on a different thread.
            long before = GC.GetTotalAllocatedBytes(precise: true);
            var pending = session.ExecuteAsync(queries[0], cancellationToken: cancellationToken);
            if (pending.IsCompleted) { throw new InvalidOperationException(ErrorMessages.InsertDidNotSuspend); }

            // The lock manager queues waiters asynchronously. Exclude the synchronous
            // part of the holder's commit on this thread, even if the INSERT has resumed.
            long releaseStart = GC.GetAllocatedBytesForCurrentThread();
            var release = transaction.CommitAsync(cancellationToken);
            long releaseBytes = GC.GetAllocatedBytesForCurrentThread() - releaseStart;
            await release;
            var result = await pending;
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - before - releaseBytes;
            if (result.AffectedCount != 1) { throw new InvalidOperationException(ErrorMessages.InsertCountInvalid); }
            if (i >= warmups)
            {
                suspended++;
                minimum = Math.Min(minimum, bytes);
            }
            await session.ExecuteAsync(queries[2], cancellationToken: cancellationToken);
        }
        Console.WriteLine($"suspended-inserts={suspended}");
        return minimum;
    }
}
