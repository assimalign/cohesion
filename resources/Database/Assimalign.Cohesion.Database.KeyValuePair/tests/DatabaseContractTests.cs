using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static string DataSet => "keyvalue";
    private static int PagesAtFirstCommit => 3;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => absent ? "CK06004" : restartable ? "CV06106" : "CV06104";

    private static ProtocolMessageFamily Family => KeyValueProtocol.Family;
    private static KeyValueDatabaseEngineBuilder CreateBuilder() => KeyValueDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(KeyValueDatabaseEngine engine, InMemoryConnectionListener listener)
        => KeyValueDatabaseServer.Create(engine, new() { Listener = listener });

    private sealed class PausedStrategy : KeyValueStorageStrategy
    {
        private readonly CreatePause _pause;

        internal PausedStrategy(CreatePause pause)
        {
            _pause = pause;
        }

        public override KeyValueStorage CreateStorage(string databaseName)
        {
            var files = _pause.OpenFiles();
            return KeyValueStorage.Create(files.Data, files.Journal, files.Backup, databaseName, StorageCommitDurability.None);
        }

        public override KeyValueStorage OpenStorage(string databaseName, bool resume = false) => throw new NotSupportedException();
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => false;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
