using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Storage;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static string DataSet => "document";
    private static int PagesAtFirstCommit => 0;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => "CD06103";

    private static ProtocolMessageFamily Family => DocumentProtocol.Family;
    private static DocumentDatabaseEngineBuilder CreateBuilder() => DocumentDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(DocumentDatabaseEngine engine, InMemoryConnectionListener listener)
        => DocumentDatabaseServer.Create(engine, new() { Listener = listener });

    private sealed class PausedStrategy : DocumentStorageStrategy
    {
        private readonly CreatePause _pause;

        internal PausedStrategy(CreatePause pause)
        {
            _pause = pause;
        }

        public override DocumentStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
        {
            var files = _pause.OpenFiles();
            return DocumentStorage.Create(files.Data, files.Journal, files.Backup, databaseName, StorageCommitDurability.None);
        }

        public override DocumentStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability, bool readOnly = false) => throw new NotSupportedException();
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => false;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
