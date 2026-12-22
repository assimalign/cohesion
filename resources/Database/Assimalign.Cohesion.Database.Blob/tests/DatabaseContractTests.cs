using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Blob.Storage;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static string DataSet => "blob";
    private static ProtocolMessageFamily Family => BlobProtocol.Family;
    private static BlobDatabaseEngineBuilder CreateBuilder() => BlobDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(BlobDatabaseEngine engine, InMemoryConnectionListener listener)
        => BlobDatabaseServer.Create(engine, new() { Listener = listener });

    private sealed class PausedStrategy(CreatePause pause) : BlobStorageStrategy
    {
        public override BlobStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
        {
            var files = pause.OpenFiles(false);
            return BlobStorage.Create(files.Data, files.Journal, files.Backup, databaseName, StorageCommitDurability.None);
        }

        public override BlobStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability, bool readOnly = false) => throw new NotSupportedException();
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => false;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
