using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Engine durability follows the backing capability, while explicit durable
/// policies are rejected before the database becomes available.
/// </summary>
public sealed class KeyValueStorageDurabilityPolicyTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(
        Path.GetTempPath(), "cohesion-keyvalue-durability-policy", Guid.NewGuid().ToString("N"));

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Memory backing serves writes without durable flushes")]
    [InlineData(null)]
    [InlineData(StorageCommitDurability.None)]
    public async Task MemoryBacking_WithUnsetOrNoneDurability_ShouldServeWritesWithoutClaimingDurabilityAsync(
        StorageCommitDurability? durability)
    {
        // Arrange
        var options = new KeyValueDatabaseEngineOptions { Durability = durability };
        await using var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", options);
        var database = await engine.CreateDatabaseAsync("memory-default");
        await using var session = await database.CreateSessionAsync();

        // Act
        var put = await database.PutAsync(session, new byte[] { 1 }, new byte[] { 7 });
        var value = await database.GetAsync(session, new byte[] { 1 });

        // Assert
        put.Applied.ShouldBeTrue();
        value.ShouldNotBeNull();
        value!.Value.Value.ToArray().ShouldBe(new byte[] { 7 });

        options.Durability.ShouldBe(durability);
        var storage = engine.GetStorageSnapshot().ShouldHaveSingleItem();
        storage.SupportsDurableFlush.ShouldBeFalse();
        storage.CommitDurability.ShouldBe(StorageCommitDurability.None);
        engine.State.ShouldBe(EngineState.Running);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Physical backing applies the configured durability policy")]
    [InlineData(null, StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Synchronous, StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped, StorageCommitDurability.Grouped)]
    public async Task CreateDatabaseAsync_PhysicalBacking_ShouldDeriveOrHonorDurablePolicyAsync(
        StorageCommitDurability? configured, StorageCommitDurability expected)
    {
        // Arrange
        await using var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions
        {
            RootPath = _rootPath,
            Durability = configured,
        });

        // Act
        await engine.CreateDatabaseAsync("physical-policy");

        // Assert
        var storage = engine.GetStorageSnapshot().ShouldHaveSingleItem();
        storage.SupportsDurableFlush.ShouldBeTrue();
        storage.CommitDurability.ShouldBe(expected);
        engine.State.ShouldBe(EngineState.Running);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Explicit durability rejects unsupported storage and releases its files")]
    [InlineData(StorageCommitDurability.Synchronous, false)]
    [InlineData(StorageCommitDurability.Grouped, false)]
    [InlineData(StorageCommitDurability.Synchronous, true)]
    [InlineData(StorageCommitDurability.Grouped, true)]
    public async Task NonDurableBacking_WithExplicitDurability_ShouldRejectOpenAndReleaseStorageAsync(
        StorageCommitDurability durability, bool openExisting)
    {
        // Arrange
        var strategy = new NonDurableStorageStrategy(openExisting);
        await using var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions
        {
            StorageStrategy = strategy,
            Durability = durability,
        });

        // Act
        var exception = await Should.ThrowAsync<NotSupportedException>(async () =>
        {
            if (openExisting)
            {
                await engine.OpenDatabaseAsync("unsupported-store");
            }
            else
            {
                await engine.CreateDatabaseAsync("unsupported-store");
            }
        });

        // Assert
        exception.Message.ShouldContain(nameof(NonDurableStorageStrategy), Case.Sensitive);
        exception.Message.ShouldContain("unsupported-store", Case.Sensitive);
        exception.Message.ShouldContain(durability.ToString(), Case.Sensitive);
        engine.GetStorageSnapshot().ShouldBeEmpty();
        engine.TryGetDatabase("unsupported-store", out _).ShouldBeFalse();
        var storage = strategy.LastStorage.ShouldNotBeNull();
        strategy.Streams.Count.ShouldBe(3);
        if (openExisting)
        {
            storage.OfflineError.ShouldBeNull();
            strategy.Streams[0].ToArray().ShouldBe(strategy.DataBeforeOpen);
            strategy.Streams[1].ToArray().ShouldBe(strategy.JournalBeforeOpen);
        }
        else
        {
            var offline = storage.OfflineError.ShouldNotBeNull();
            offline.Cause.ShouldBe(StorageOfflineCause.RecoveryInterrupted);
            offline.Message.ShouldContain("Creation of database 'unsupported-store' did not finish. If the next open fails, follow the instructions in its error message.", Case.Sensitive);
        }
        foreach (var stream in strategy.Streams)
        {
            stream.CanRead.ShouldBeFalse();
        }
        engine.State.ShouldBe(EngineState.Running);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    private sealed class NonDurableStorageStrategy : KeyValueStorageStrategy
    {
        private readonly bool _exists;
        internal NonDurableStorageStrategy(bool exists) { _exists = exists; }
        internal KeyValueStorage? LastStorage { get; private set; }
        internal List<MemoryStream> Streams { get; } = [];
        internal byte[] DataBeforeOpen { get; private set; } = [];
        internal byte[] JournalBeforeOpen { get; private set; } = [];

        public override KeyValueStorage CreateStorage(string databaseName)
        {
            var data = new MemoryStream();
            var journal = new MemoryStream();
            var backup = new MemoryStream();
            Streams.AddRange([data, journal, backup]);
            return LastStorage = KeyValueStorage.Create(data, journal, backup, databaseName);
        }

        public override KeyValueStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
        {
            var data = new MemoryStream();
            var journal = new MemoryStream();
            var backup = new MemoryStream();
            KeyValueStorage.Create(data, journal, backup, databaseName).Dispose();

            DataBeforeOpen = data.ToArray();
            JournalBeforeOpen = journal.ToArray();
            return LastStorage = KeyValueStorage.Open(
                Reopen(DataBeforeOpen), Reopen(JournalBeforeOpen), Reopen(backup.ToArray()), checkpointOnOpen: false);
        }

        private MemoryStream Reopen(byte[] bytes)
        {
            var stream = new MemoryStream();
            stream.Write(bytes);
            stream.Position = 0;
            Streams.Add(stream);
            return stream;
        }

        public override bool StorageExists(string databaseName) => _exists;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => _exists ? ["unsupported-store"] : [];

        public override void DropStorage(string databaseName) { }
    }
}
