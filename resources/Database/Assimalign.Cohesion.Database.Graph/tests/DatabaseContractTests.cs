using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Storage;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static string DataSet => "graph";
    private static int PagesAtFirstCommit => 0;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => "CG06018";

    private static ProtocolMessageFamily Family => GraphProtocol.Family;
    private static GraphDatabaseEngineBuilder CreateBuilder() => GraphDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(GraphDatabaseEngine engine, InMemoryConnectionListener listener)
        => GraphDatabaseServer.Create(engine, new() { Listener = listener });

    private sealed class PausedStrategy : GraphStorageStrategy
    {
        private readonly CreatePause _pause;

        internal PausedStrategy(CreatePause pause)
        {
            _pause = pause;
        }

        public override GraphStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
        {
            var files = _pause.OpenFiles();
            return GraphStorage.Create(files.Data, files.Journal, files.Backup, databaseName, StorageCommitDurability.None);
        }

        public override GraphStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability, bool readOnly = false) => throw new NotSupportedException();
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => false;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
