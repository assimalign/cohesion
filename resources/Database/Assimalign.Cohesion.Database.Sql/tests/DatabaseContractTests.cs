using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static string DataSet => "sql";
    private static int PagesAtFirstCommit => 2;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => absent ? "CK06004" : "CS03401";

    private static ProtocolMessageFamily Family => SqlProtocol.Family;
    private static SqlDatabaseEngineBuilder CreateBuilder() => SqlDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(SqlDatabaseEngine engine, InMemoryConnectionListener listener)
        => SqlDatabaseServer.Create(engine, new() { Listener = listener });

    private sealed class PausedStrategy : SqlStorageStrategy
    {
        private readonly CreatePause _pause;

        internal PausedStrategy(CreatePause pause)
        {
            _pause = pause;
        }

        public override SqlStorage CreateStorage(string databaseName)
        {
            var files = _pause.OpenFiles();
            return SqlStorage.Create(files.Data, files.Journal, files.Backup, databaseName, StorageCommitDurability.None);
        }

        public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => false;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
