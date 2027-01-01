using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// The version purge runs beside the sessions and does not end with them, so a close can meet it.
/// </summary>
public sealed class KeyValueCloseBesidePurgeTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "cohesion-kv-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath)) { Directory.Delete(_rootPath, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Close: a database closes and drops while the version purge holds pages")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_PurgeHoldsPages_ShouldWaitAndSucceed(bool drop)
    {
        // Arrange: the purge has deleted the entries of its first bracket, whose pages stay pinned until it commits.
        const int keys = 200;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = KeyValueDatabaseEngine.Create("close-purge", new KeyValueDatabaseEngineOptions { RootPath = _rootPath, MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("db", token);
        // Without its signal the index worker sleeps. Only the purge removes old entries then.
        database.IndexPruning.Filled = null;
        await using (var session = await database.CreateSessionAsync(token))
        {
            await using var transaction = await session.BeginTransactionAsync(token);
            for (int i = 0; i < keys; i++) { await database.PutAsync(session, Key(i), new byte[8], cancellationToken: token); }
            await transaction.CommitAsync(token);
            for (int i = 1; i < 100; i++) { await database.TryDeleteAsync(session, Key(i), cancellationToken: token); }
        }
        using var inside = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        SetPruneObserver(database.Coordinator.VersionStore, () =>
        {
            inside.Set();
            resume.Wait(token);
        });
        var purge = DedicatedTestTask.Run(() => { database.Coordinator.RunVersionPurgePass(token); }, token);
        inside.Wait(token);
        var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);

        // Act
        var close = DedicatedTestTask.Run(() => drop ? engine.DropDatabaseAsync("db", token).AsTask() : database.DisposeAsync().AsTask(), token);
        SpinWait.SpinUntil(() => close.IsCompleted || gate.WaitForAdmissionAsync().AsTask().IsFaulted, TimeSpan.FromSeconds(20)).ShouldBeTrue();
        resume.Set();
        await close.WaitAsync(token);
        await Should.ThrowAsync<ObjectDisposedException>(() => purge.WaitAsync(token));

        // Assert
        if (drop)
        {
            Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories).ShouldNotContain(path => Path.GetRelativePath(_rootPath, path).Contains("db", StringComparison.Ordinal));
            await engine.CreateDatabaseAsync("db", token);
            return;
        }
        var reopened = await engine.OpenDatabaseAsync("db", token);
        reopened.IndexPruning.Filled = null;
        await using var reader = await reopened.CreateSessionAsync(token);
        for (int i = 0; i < keys; i++)
        { (await reopened.GetAsync(reader, Key(i), token)).HasValue.ShouldBe(i is 0 or >= 100); }
        reopened.Coordinator.RunVersionPurgePass(token).ShouldBeGreaterThan(0);
    }

    private static byte[] Key(int value)
    {
        byte[] key = new byte[32];
        BinaryPrimitives.WriteInt32BigEndian(key, value);
        return key;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_PruneBatchApplied")]
    private static extern void SetPruneObserver(RecordSpaceVersionStore store, Action? observer);
}
