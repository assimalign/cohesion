using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// A developer may block on what a session, a database, a collection or a stream returns. The call
/// often returns before its work has completed, because a commit waits for the journal flush of
/// another client. A task of a pooling builder throws when a caller blocks on it then, so none of
/// these calls may hand one out.
/// </summary>
[Collection(nameof(DatabaseEventSourceCollection))]
public sealed class DatabaseBlockingCallerTests
{
    private const int callers = 8;

    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The public call that starts a write.
    /// </summary>
    public enum WriteCall
    {
        SqlStatement,
        KeyValueRequest,
        KeyValuePut,
        KeyValueDelete,
        DocumentStatement,
        DocumentPut,
        DocumentDelete,
        GraphStatement,
        GraphNode,
        BlobClose,
        BlobDelete,
    }

    /// <summary>
    /// The public call whose traced form awaits a core that still runs.
    /// </summary>
    public enum TracedCall
    {
        Statement,
        Request,
        Create,
        Open,
        Drop,
    }

    public static TheoryData<WriteCall, bool> Writes
    {
        get
        {
            var data = new TheoryData<WriteCall, bool>();
            foreach (var call in Enum.GetValues<WriteCall>())
            {
                data.Add(call, false);
                data.Add(call, true);
            }

            return data;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Blocking caller: Should wait for a write that commits behind another client")]
    [MemberData(nameof(Writes))]
    public async Task GetResult_WritesOfManyClients_ShouldWaitForEach(WriteCall call, bool traced)
    {
        // Arrange: files, because only a durable flush lets a commit wait for another client.
        var root = Directory.CreateTempSubdirectory();
        var owned = new List<IAsyncDisposable>();
        try
        {
            var writers = await CreateWritersAsync(call, root.FullName, owned);
            using var recorder = traced ? new EventSourceRecorder(DatabaseEventSource.Log, EventLevel.Verbose) : null;
            var clock = Stopwatch.StartNew();
            int waited = 0;

            // Act: each caller has a thread of its own, so the pool can complete what they wait for.
            await Task.WhenAll(writers.Select(write => DedicatedTestTask.Run(() =>
            {
                for (int turn = 0; Volatile.Read(ref waited) < callers && clock.Elapsed < _patience; turn++)
                {
                    if (write(turn)) { Interlocked.Increment(ref waited); }
                }
            })));

            // Assert: at least this many writes had not completed when their call returned.
            waited.ShouldBeGreaterThanOrEqualTo(callers);
        }
        finally
        {
            for (int i = owned.Count - 1; i >= 0; i--) { await owned[i].DisposeAsync(); }
            root.Delete(recursive: true);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Blocking caller: Should wait for a traced call whose core still runs")]
    [InlineData(TracedCall.Statement)]
    [InlineData(TracedCall.Request)]
    [InlineData(TracedCall.Create)]
    [InlineData(TracedCall.Open)]
    [InlineData(TracedCall.Drop)]
    public async Task GetResult_TracedCoreStillRuns_ShouldWaitForIt(TracedCall call)
    {
        // Arrange
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = new TestEngine("blocking");
        var database = new TestDatabase("db", engine);
        await using var session = new TestSession(database) { ExecuteBarrier = release.Task };
        engine.CreateOperation = async () => { await release.Task; return database; };
        engine.OpenOperation = async (_, _) => { await release.Task; return database; };
        engine.DropOperation = async () => await release.Task;
        using var recorder = new EventSourceRecorder(DatabaseEventSource.Log, EventLevel.Verbose);
        Thread? caller = null;

        // Act: the core ends only after the caller blocks, or after its wait has failed.
        var blocked = DedicatedTestTask.Run(() =>
        {
            Volatile.Write(ref caller, Thread.CurrentThread);
            return call switch
            {
                TracedCall.Statement => Block(session.ExecuteAsync("statement"), out _),
                TracedCall.Request => Block(session.ExecuteAsync(new TestRequest()), out _),
                TracedCall.Create => Block(engine.CreateDatabaseAsync("db"), out _),
                TracedCall.Open => Block(engine.OpenDatabaseAsync("db"), out _),
                _ => Block(engine.DropDatabaseAsync("db")),
            };
        });
        bool reached = SpinWait.SpinUntil(() => blocked.IsCompleted
            || (Volatile.Read(ref caller)?.ThreadState & System.Threading.ThreadState.WaitSleepJoin) is not (null or 0), _patience);
        release.SetResult();

        // Assert
        reached.ShouldBeTrue();
        (await blocked).ShouldBeTrue();
    }

    // Blocks on the task that the call returned, not on a copy of it, and tells whether the call
    // had returned before its work completed.
    private static bool Block<T>(ValueTask<T> pending, out T result)
    {
        bool waits = !pending.IsCompleted;
        result = pending.GetAwaiter().GetResult();
        return waits;
    }

    private static bool Block(ValueTask pending)
    {
        bool waits = !pending.IsCompleted;
        pending.GetAwaiter().GetResult();
        return waits;
    }

    // Creates one writer per caller. Each has a session of its own and tells whether its write had
    // to wait.
    private static async Task<Func<int, bool>[]> CreateWritersAsync(WriteCall call, string root, List<IAsyncDisposable> owned)
    {
        var writers = new Func<int, bool>[callers];
        switch (call)
        {
            case WriteCall.SqlStatement:
            {
                var engine = SqlDatabaseEngine.Create("blocking", new() { RootPath = root });
                owned.Add(engine);
                var database = await engine.CreateDatabaseAsync("items");
                await using (var setup = await database.CreateSessionAsync())
                {
                    await setup.ExecuteAsync("CREATE TABLE items (id INT NOT NULL)");
                }

                for (int i = 0; i < callers; i++)
                {
                    var session = await database.CreateSessionAsync();
                    owned.Add(session);
                    writers[i] = turn => Block(session.ExecuteAsync($"INSERT INTO items VALUES ({turn})"), out _);
                }

                break;
            }

            case WriteCall.KeyValueRequest or WriteCall.KeyValuePut or WriteCall.KeyValueDelete:
            {
                var engine = KeyValueDatabaseEngine.Create("blocking", new() { RootPath = root });
                owned.Add(engine);
                var database = await engine.CreateDatabaseAsync("items");
                for (int i = 0; i < callers; i++)
                {
                    var session = await database.CreateSessionAsync();
                    owned.Add(session);
                    byte[] key = [(byte)i];
                    writers[i] = turn =>
                    {
                        byte[] value = BitConverter.GetBytes(turn);
                        if (call == WriteCall.KeyValueRequest)
                        {
                            return Block(session.ExecuteAsync(new KeyValuePutRequest(key, value)), out _);
                        }

                        bool waits = Block(database.PutAsync(session, key, value), out _);
                        return call == WriteCall.KeyValuePut ? waits : Block(database.TryDeleteAsync(session, key), out _);
                    };
                }

                break;
            }

            case WriteCall.DocumentStatement or WriteCall.DocumentPut or WriteCall.DocumentDelete:
            {
                var engine = DocumentDatabaseEngine.Create("blocking", new() { RootPath = root });
                owned.Add(engine);
                var database = await engine.CreateDatabaseAsync("items");
                await using (var setup = await database.CreateSessionAsync())
                {
                    await setup.CreateCollectionAsync("items");
                }

                for (int i = 0; i < callers; i++)
                {
                    var session = await database.CreateSessionAsync();
                    owned.Add(session);
                    var collection = await session.GetCollectionAsync("items");
                    int caller = i;
                    writers[i] = turn =>
                    {
                        string id = $"{caller}-{turn}";
                        if (call == WriteCall.DocumentStatement)
                        {
                            return Block(session.ExecuteAsync($"INSERT INTO items (KEY, VALUE) VALUES ('{id}', {{\"turn\": {turn}}})"), out _);
                        }

                        byte[] content = Encoding.UTF8.GetBytes($"{{\"turn\": {turn}}}");
                        bool waits = Block(collection.PutAsync(session, id, content), out _);
                        return call == WriteCall.DocumentPut ? waits : Block(collection.DeleteAsync(session, id), out _);
                    };
                }

                break;
            }

            case WriteCall.GraphStatement or WriteCall.GraphNode:
            {
                var engine = GraphDatabaseEngine.Create("blocking", new() { RootPath = root });
                owned.Add(engine);
                var database = await engine.CreateDatabaseAsync("items");
                for (int i = 0; i < callers; i++)
                {
                    var session = await database.CreateSessionAsync();
                    owned.Add(session);
                    writers[i] = turn => call == WriteCall.GraphStatement
                        ? Block(session.ExecuteAsync($"INSERT (:Item {{turn: {turn}}})"), out _)
                        : Block(database.CreateNodeAsync(session, ["Item"]), out _);
                }

                break;
            }

            default:
            {
                var engine = BlobDatabaseEngine.Create("blocking", new() { RootPath = root });
                owned.Add(engine);
                var database = await engine.CreateDatabaseAsync("items");
                await using (var setup = await database.CreateSessionAsync())
                {
                    await setup.CreateContainerAsync("items");
                }

                for (int i = 0; i < callers; i++)
                {
                    var session = await database.CreateSessionAsync();
                    owned.Add(session);
                    var container = await session.GetContainerAsync("items");
                    string name = $"item-{i}";
                    writers[i] = turn =>
                    {
                        _ = Block(container.OpenWriteAsync(name), out var stream);
                        _ = Block(stream.WriteAsync(BitConverter.GetBytes(turn)));
                        bool waits = Block(stream.DisposeAsync());
                        return call == WriteCall.BlobClose ? waits : Block(container.DeleteAsync(name), out _);
                    };
                }

                break;
            }
        }

        return writers;
    }
}
