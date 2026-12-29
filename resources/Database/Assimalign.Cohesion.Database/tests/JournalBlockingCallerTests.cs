using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Tests;

[Collection(ThreadPoolSaturationCollection.Name)]
public sealed class JournalBlockingCallerTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Journal: engine bootstrap and recovery publish with no pool worker available")]
    [InlineData("KeyValue")]
    [InlineData("Sql")]
    [InlineData("Documents")]
    [InlineData("Graph")]
    [InlineData("Blob")]
    public async Task OpenDatabaseAsync_PoolHeld_ShouldFinishBootstrapAndRecovery(string model)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using DatabaseEngine engine = model switch
            {
                "Sql" => SqlDatabaseEngine.Create("journal", new() { RootPath = root.FullName }),
                "KeyValue" => KeyValueDatabaseEngine.Create("journal", new() { RootPath = root.FullName }),
                "Documents" => DocumentDatabaseEngine.Create("journal", new() { RootPath = root.FullName }),
                "Graph" => GraphDatabaseEngine.Create("journal", new() { RootPath = root.FullName }),
                _ => BlobDatabaseEngine.Create("journal", new() { RootPath = root.FullName })
            };

            Task<DatabaseInstance> create;
            using (var pool = ThreadPoolSaturation.Start())
            {
                create = DedicatedTestTask.Run(async () => await engine.CreateDatabaseAsync("items"));
                SpinWait.SpinUntil(() => create.IsCompleted, TimeSpan.FromSeconds(15)).ShouldBeTrue();
                pool.HasHeld.ShouldBeTrue();
            }
            await (await create).DisposeAsync();
            engine.TryGetDatabase("items", out _).ShouldBeFalse();

            // Reopen runs its synchronous bootstrap on an open thread. The public
            // async wrapper dispatches its response through the pool after publication.
            Task<DatabaseInstance> opening;
            DatabaseInstance? published = null;
            using (var pool = ThreadPoolSaturation.Start())
            {
                opening = engine.OpenDatabaseAsync("items").AsTask();
                SpinWait.SpinUntil(() => engine.TryGetDatabase("items", out published), TimeSpan.FromSeconds(15)).ShouldBeTrue();
                pool.HasHeld.ShouldBeTrue();
            }
            (await opening).ShouldBeSameAs(published);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Journal: concurrent synchronous blob writers and readers never wait for a pool continuation")]
    public async Task Dispose_ManyBlobWritersWithPoolHeld_ShouldCommitAndReleaseReaders()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using var engine = BlobDatabaseEngine.Create("journal", new() { RootPath = root.FullName });
            var database = await engine.CreateDatabaseAsync("items");
            await using var setup = await database.CreateSessionAsync();
            await setup.CreateContainerAsync("files");
            const int count = 16;
            var streams = new Stream[count];
            var sessions = new BlobDatabaseSession[count];
            for (int i = 0; i < count; i++)
            {
                sessions[i] = await database.CreateSessionAsync();
                var container = await sessions[i].GetContainerAsync("files");
                streams[i] = await container.OpenWriteAsync($"item-{i}");
            }

            using var start = new ManualResetEventSlim();
            Task[] writes;
            using (var pool = ThreadPoolSaturation.Start())
            {
                writes = streams.Select((stream, i) => DedicatedTestTask.Run(() =>
                {
                    start.Wait();
                    using (stream)
                    {
                        stream.Write([(byte)i]);
                        stream.Flush();
                    }
                })).ToArray();
                start.Set();
                SpinWait.SpinUntil(() => writes.All(task => task.IsCompleted), TimeSpan.FromSeconds(15)).ShouldBeTrue();
                pool.HasHeld.ShouldBeTrue();
            }
            await Task.WhenAll(writes);

            var files = await setup.GetContainerAsync("files");
            for (int i = 0; i < count; i++)
            {
                var read = await files.OpenReadAsync($"item-{i}");
                using var pool = ThreadPoolSaturation.Start();
                var consume = DedicatedTestTask.Run(() =>
                {
                    using (read) { read.ReadByte().ShouldBe(i); }
                });
                SpinWait.SpinUntil(() => consume.IsCompleted, TimeSpan.FromSeconds(10)).ShouldBeTrue();
                pool.HasHeld.ShouldBeTrue();
                await consume;
            }
            foreach (var session in sessions) { await session.DisposeAsync(); }
        }
        finally { root.Delete(recursive: true); }
    }
}
