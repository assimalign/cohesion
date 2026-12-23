using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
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

    private sealed class PausedStrategy : SqlTestStorageStrategy
    {
        private readonly CreatePause _pause;
        private readonly Func<bool, (StorageStream Data, StorageStream Journal, StorageStream Backup)> _openFiles;

        internal PausedStrategy(CreatePause pause)
        {
            _pause = pause;
            _openFiles = pause.OpenFiles;
        }

        protected override SqlStorage CreateStorageCore(Target target) => target.CreatePaused(_openFiles);

        internal override void CompleteCreation(string databaseName) => ClearCreationClaim(_pause.DirectoryPath);

        protected override SqlStorage OpenStorageCore(Target target, CancellationToken cancellationToken, bool readOnly) => throw new NotSupportedException();
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        protected override bool StorageExistsCore(Target target) => false;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
