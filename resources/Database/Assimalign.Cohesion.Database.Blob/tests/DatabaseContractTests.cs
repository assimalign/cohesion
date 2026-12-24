using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string storageCode = "CB06005";
    private const string offlineCode = "CB06002";
    private static string DataSet => "blob";
    private static long UnfinishedGeneration => 0;
    private static int PagesAtFirstCommit => 0;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => absent && !restartable ? "CK06004" : "CB06004";

    private static ProtocolMessageFamily Family => BlobProtocol.Family;
    private static BlobDatabaseEngineBuilder CreateBuilder() => BlobDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(BlobDatabaseEngine engine, InMemoryConnectionListener listener)
        => BlobDatabaseServer.Create(engine, new() { Listener = listener });

    private static async Task WriteDataAsync(BlobDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        var container = await session.CreateContainerAsync("items");
        await using var stream = await container.OpenWriteAsync("seven");
        stream.WriteByte(7);
    }

    private static async Task WriteUnfinishedAsync(BlobDatabase database, BlobDatabaseSession session, int number)
    {
        var container = await session.GetContainerAsync("items");
        await using var stream = await container.OpenWriteAsync($"pending-{number}");
        stream.WriteByte((byte)number);
    }

    private static async Task<int> ReadDataAsync(BlobDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        var container = await session.GetContainerAsync("items");
        await using var stream = await container.OpenReadAsync("seven");
        return stream.ReadByte();
    }

    private sealed partial class HeaderReadStrategy : BlobStorageStrategy
    {
        public override BlobStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw new NotSupportedException();
        public override BlobStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability, bool readOnly = false)
            => OpenFiles(readOnly, (data, journal, backup) => BlobStorage.Open(data, journal, backup, checkpointOnOpen: false, durability));
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => true;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => ["Sales"];
    }

    private sealed partial class FailingStrategy : BlobStorageStrategy
    {
        public override BlobStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw _failure;
        public override BlobStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability, bool readOnly = false)
            => throw _failure;
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => _exists;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => _exists ? ["Sales"] : [];
    }

    private sealed class PausedStrategy : BlobStorageStrategy
    {
        private readonly CreatePause _pause;

        internal PausedStrategy(CreatePause pause)
        {
            _pause = pause;
        }

        public override BlobStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
        {
            var files = _pause.OpenFiles();
            return BlobStorage.Create(files.Data, files.Journal, files.Backup, databaseName, _pause.Durability);
        }

        public override BlobStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability, bool readOnly = false) => throw new NotSupportedException();
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => false;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
