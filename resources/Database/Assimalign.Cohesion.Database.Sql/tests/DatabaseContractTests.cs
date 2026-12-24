using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string storageCode = "CS06041";
    private const string offlineCode = "CS04004";
    private static string DataSet => "sql";
    private static long UnfinishedGeneration => 1;
    private static int PagesAtFirstCommit => 2;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => absent && !restartable ? "CK06004" : "CS03401";

    private static ProtocolMessageFamily Family => SqlProtocol.Family;
    private static SqlDatabaseEngineBuilder CreateBuilder() => SqlDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(SqlDatabaseEngine engine, InMemoryConnectionListener listener)
        => SqlDatabaseServer.Create(engine, new() { Listener = listener });

    private static async Task WriteDataAsync(SqlDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE items (id INT PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO items VALUES (7)");
    }

    private static async Task WriteUnfinishedAsync(SqlDatabase database, SqlDatabaseSession session, int number)
    {
        await session.ExecuteAsync($"INSERT INTO items VALUES ({number})");
    }

    private static async Task<int> ReadDataAsync(SqlDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT id FROM items");
        var values = new List<int>();
        await foreach (var row in result.GetRowsAsync()) { values.Add(Convert.ToInt32(row.GetValue(0))); }
        return values.ShouldHaveSingleItem();
    }

    private sealed partial class HeaderReadStrategy : SqlStorageStrategy
    {
        public override SqlStorage CreateStorage(string databaseName) => throw new NotSupportedException();
        public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
            => OpenFiles(false, (data, journal, backup) => OpenExisting(databaseName, data, journal, backup, null, resume, cancellationToken));
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => true;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => ["Sales"];
    }

    private sealed partial class FailingStrategy : SqlStorageStrategy
    {
        public override SqlStorage CreateStorage(string databaseName) => throw _failure;
        public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
            => throw _failure;
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => _exists;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => _exists ? ["Sales"] : [];
    }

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
            return SqlStorage.Create(files.Data, files.Journal, files.Backup, databaseName, _pause.Durability);
        }

        public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => false;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
