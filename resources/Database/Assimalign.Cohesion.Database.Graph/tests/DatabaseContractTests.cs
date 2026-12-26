using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string storageCode = "CG06006";
    private const string offlineCode = "CG06012";
    private static string DataSet => "graph";
    private static long UnfinishedGeneration => 0;
    private static int PagesAtFirstCommit => 0;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => absent && !restartable ? "CK06004" : "CG06018";

    private static ProtocolMessageFamily Family => GraphProtocol.Family;
    private static GraphDatabaseEngineBuilder CreateBuilder() => GraphDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(GraphDatabaseEngine engine, InMemoryConnectionListener listener)
        => GraphDatabaseServer.Create(engine, new() { Listener = listener });

    private static async Task WriteDataAsync(GraphDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N {k:7})");
    }

    private static async Task WriteUnfinishedAsync(GraphDatabase database, GraphDatabaseSession session, int number)
    {
        await session.ExecuteAsync($"INSERT (:N {{k:{number}}})");
    }

    private static async Task<int> ReadDataAsync(GraphDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("MATCH (n:N) RETURN n.k");
        var values = new List<int>();
        await foreach (var row in result.GetRowsAsync()) { values.Add(Convert.ToInt32(row.GetValue(0))); }
        return values.ShouldHaveSingleItem();
    }

    // Whether the session ends after a failed request.
    private static bool EndsAfterFailure => false;

    private static void AddPrincipals(GraphDatabaseBuilder database, DeclaredPrincipal[] principals)
    {
        foreach (var principal in principals)
        {
            database.AddPrincipal(principal.Name, principal.Role, principal.Choose);
        }
    }

    private static bool EndsResponse(ProtocolMessageType type) => type == ProtocolMessageType.Ready;

    // Only Documents has a frame of its own for a failed request.
    private static (ProtocolErrorCode Code, string? Diagnostic, string Message)? DecodeFailure(ProtocolFrame frame) => null;

    // Every kind of request that a client can send, in an order in which all of them succeed.
    private static ProtocolFrame[][] Requests =>
    [
        [new((ProtocolMessageType)GraphProtocolMessageType.ExecutePaths, GraphProtocolExecuteMessage.Create("MATCH (n:N) RETURN n").Encode())],
        [new((ProtocolMessageType)GraphProtocolMessageType.Execute, GraphProtocolExecuteMessage.Create("MATCH (n:N) DELETE n").Encode())],
    ];

    private sealed partial class HeaderReadStrategy : GraphStorageStrategy
    {
        public override GraphStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw new NotSupportedException();
        public override GraphStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => OpenFiles(false, (data, journal, backup) => OpenExisting(databaseName, data, journal, backup, durability));
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => true;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => ["Sales"];
    }

    private static ValueTask<GraphDatabaseEngine> BuildAsync(ImageStrategy strategy)
    {
        var builder = CreateBuilder();
        builder.Options.StorageStrategy = strategy;
        return builder.BuildAsync(CancellationToken.None);
    }

    private sealed partial class ImageStrategy : GraphStorageStrategy
    {
        public override GraphStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw new NotSupportedException();
        public override GraphStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => OpenImage((data, journal, backup) => OpenExisting(databaseName, data, journal, backup, durability));
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => true;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => ["sales"];
    }

    private sealed partial class FailingStrategy : GraphStorageStrategy
    {
        public override GraphStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw _failure;
        public override GraphStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw _failure;
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => _exists;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => _exists ? ["Sales"] : [];
    }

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
            return GraphStorage.Create(files.Data, files.Journal, files.Backup, databaseName, _pause.Durability);
        }

        public override GraphStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability) => throw new NotSupportedException();
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => false;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
