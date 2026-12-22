using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static string DataSet => "sql";
    private static ProtocolMessageFamily Family => SqlProtocol.Family;
    private static SqlDatabaseEngineBuilder CreateBuilder() => SqlDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(SqlDatabaseEngine engine, InMemoryConnectionListener listener)
        => SqlDatabaseServer.Create(engine, new() { Listener = listener });

    private sealed class PausedStrategy(CreatePause pause) : SqlStorageStrategy
    {
        public override SqlStorage CreateStorage(string databaseName, bool catalog)
        {
            var files = pause.OpenFiles(catalog);
            return SqlStorage.Create(files.Data, files.Journal, files.Backup, GetLabel(databaseName, catalog), StorageCommitDurability.None);
        }

        internal override void CompleteCreation(string databaseName) => File.Delete(Path.Combine(pause.DirectoryPath, CreationFileName));

        public override SqlStorage OpenStorage(string databaseName, bool catalog, CancellationToken cancellationToken = default, bool readOnly = false) => throw new NotSupportedException();
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName, bool catalog) => false;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
