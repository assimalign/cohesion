using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Engine durability follows the backing capability, while explicit durable
/// policies are rejected before the database becomes available.
/// </summary>
public sealed class SqlStorageDurabilityPolicyTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(
        Path.GetTempPath(), "cohesion-sql-durability-policy", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(null)]
    [InlineData(StorageCommitDurability.None)]
    public async Task MemoryBacking_WithUnsetOrNoneDurability_ShouldServeWritesWithoutClaimingDurability(
        StorageCommitDurability? durability)
    {
        var options = new SqlDatabaseEngineOptions { Durability = durability };
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var database = await engine.CreateDatabaseAsync("memory-default");
        await using var session = await database.CreateSessionAsync();

        await session.ExecuteAsync("CREATE TABLE items (id INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO items (id) VALUES (7)");
        var result = (await session.ExecuteAsync("SELECT id FROM items")).ShouldBeAssignableTo<DatabaseResultSet>();
        var values = new List<int>();
        await foreach (var row in result!.GetRowsAsync())
        {
            values.Add(Convert.ToInt32(row.GetValue(0)));
        }
        values.ShouldBe([7]);

        options.Durability.ShouldBe(durability);
        var storage = engine.GetStorageSnapshot().ShouldHaveSingleItem();
        storage.ShouldBeSameAs(database.DataStorage);
        storage.SupportsDurableFlush.ShouldBeFalse();
        storage.CommitDurability.ShouldBe(StorageCommitDurability.None);
        engine.State.ShouldBe(EngineState.Running);
    }

    [Theory]
    [InlineData(null, StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Synchronous, StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped, StorageCommitDurability.Grouped)]
    public async Task PhysicalBacking_ShouldDeriveOrHonorDurablePolicy(
        StorageCommitDurability? configured, StorageCommitDurability expected)
    {
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions
        {
            RootPath = _rootPath,
            Durability = configured,
        });
        await engine.CreateDatabaseAsync("physical-policy");
        string directory = Path.Combine(_rootPath, "physical-policy");
        Directory.GetFileSystemEntries(directory).ShouldBe(
            new[] { Path.Combine(directory, "sql.dat"), Path.Combine(directory, "sql.log"), Path.Combine(directory, "sql.bak") },
            ignoreOrder: true);

        var storage = engine.GetStorageSnapshot().ShouldHaveSingleItem();
        storage.SupportsDurableFlush.ShouldBeTrue();
        storage.CommitDurability.ShouldBe(expected);
        engine.State.ShouldBe(EngineState.Running);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Unsupported durability: only a new storage is fenced before disposal")]
    [InlineData(StorageCommitDurability.Synchronous, false)]
    [InlineData(StorageCommitDurability.Grouped, false)]
    [InlineData(StorageCommitDurability.Synchronous, true)]
    [InlineData(StorageCommitDurability.Grouped, true)]
    public async Task NonDurableBacking_WithExplicitDurability_ShouldRejectOpenAndReleaseStorage(
        StorageCommitDurability durability, bool openExisting)
    {
        // Arrange
        var strategy = new NonDurableStorageStrategy(openExisting);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions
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
            strategy.Streams[0].ToArray().ShouldBe(strategy.BeforeOpen.Data);
            strategy.Streams[1].ToArray().ShouldBe(strategy.BeforeOpen.Journal);
            strategy.Streams[2].ToArray().ShouldBe(strategy.BeforeOpen.Backup);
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

    private sealed class NonDurableStorageStrategy : SqlStorageStrategy
    {
        private readonly bool _exists;
        internal NonDurableStorageStrategy(bool exists) { _exists = exists; }
        internal List<MemoryStream> Streams { get; } = [];
        internal SqlStorage? LastStorage { get; private set; }
        internal (byte[] Data, byte[] Journal, byte[] Backup) BeforeOpen { get; private set; }

        public override SqlStorage CreateStorage(string databaseName)
        {
            var data = new MemoryStream();
            var journal = new MemoryStream();
            var backup = new MemoryStream();
            Streams.AddRange([data, journal, backup]);
            return LastStorage = SqlStorage.Create(data, journal, backup, databaseName);
        }

        public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
        {
            using var data = new MemoryStream();
            using var journal = new MemoryStream();
            using var backup = new MemoryStream();
            using (SqlStorage.Create(data, journal, backup, databaseName)) { }
            BeforeOpen = (data.ToArray(), journal.ToArray(), backup.ToArray());
            foreach (byte[] bytes in new[] { BeforeOpen.Data, BeforeOpen.Journal, BeforeOpen.Backup })
            {
                var stream = new MemoryStream();
                stream.Write(bytes);
                stream.Position = 0;
                Streams.Add(stream);
            }
            return LastStorage = SqlStorage.Open(Streams[0], Streams[1], Streams[2], checkpointOnOpen: false);
        }

        public override bool StorageExists(string databaseName) => _exists;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => _exists ? ["unsupported-store"] : [];

        public override void DropStorage(string databaseName) { }
    }
}
