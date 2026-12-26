using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string storageCode = "CD06104";
    private const string offlineCode = "CD06102";
    private static string DataSet => "document";
    private static long UnfinishedGeneration => 0;
    private static int PagesAtFirstCommit => 0;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => absent && !restartable ? "CK06004" : "CD06103";

    private static ProtocolMessageFamily Family => DocumentProtocol.Family;
    private static DocumentDatabaseEngineBuilder CreateBuilder() => DocumentDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(DocumentDatabaseEngine engine, InMemoryConnectionListener listener)
        => DocumentDatabaseServer.Create(engine, new() { Listener = listener });

    private static async Task WriteDataAsync(DocumentDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('one', {'score':7})");
    }

    private static async Task WriteUnfinishedAsync(DocumentDatabase database, DocumentDatabaseSession session, int number)
    {
        await session.ExecuteAsync($"INSERT INTO items (KEY, VALUE) VALUES ('pending-{number}', {{'score':{number}}})");
    }

    private static async Task<int> ReadDataAsync(DocumentDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT score FROM items");
        var values = new List<int>();
        await foreach (var row in result.GetRowsAsync()) { values.Add(Convert.ToInt32(row.GetValue(0))); }
        return values.ShouldHaveSingleItem();
    }

    // Whether the session ends after a failed request.
    private static bool EndsAfterFailure => false;

    private static void AddPrincipals(DocumentDatabaseBuilder database, DeclaredPrincipal[] principals)
    {
        foreach (var principal in principals)
        {
            database.AddPrincipal(principal.Name, principal.Role, principal.Choose);
        }
    }

    private static bool EndsResponse(ProtocolMessageType type) => type == ProtocolMessageType.Ready;

    // Only Documents has a frame of its own for a failed request.
    private static (ProtocolErrorCode Code, string? Diagnostic, string Message)? DecodeFailure(ProtocolFrame frame)
    {
        if (frame.Type != (ProtocolMessageType)DocumentProtocolMessageType.Failure) { return null; }
        var failure = DocumentProtocolFailureMessage.Decode(frame.Payload.Span);
        return (failure.Code, failure.Diagnostics[0].Code, failure.Message);
    }

    // Every kind of request that a client can send, in an order in which all of them succeed.
    private static ProtocolFrame[][] Requests =>
    [
        [new((ProtocolMessageType)DocumentProtocolMessageType.Command, new DocumentProtocolCommandMessage(DocumentProtocolOperation.Get, "items", "one").Encode())],
        [new((ProtocolMessageType)DocumentProtocolMessageType.Command, new DocumentProtocolCommandMessage(DocumentProtocolOperation.Put, "items", "two", Content: "{}"u8.ToArray()).Encode())],
        [new((ProtocolMessageType)DocumentProtocolMessageType.Command, new DocumentProtocolCommandMessage(DocumentProtocolOperation.Delete, "items", "two").Encode())],
        [new((ProtocolMessageType)DocumentProtocolMessageType.Command, new DocumentProtocolCommandMessage(DocumentProtocolOperation.CreateCollection, "more").Encode())],
        [new((ProtocolMessageType)DocumentProtocolMessageType.Command, new DocumentProtocolCommandMessage(DocumentProtocolOperation.GetCollection, "more").Encode())],
        [new((ProtocolMessageType)DocumentProtocolMessageType.Command, new DocumentProtocolCommandMessage(DocumentProtocolOperation.ListCollections).Encode())],
        [new((ProtocolMessageType)DocumentProtocolMessageType.Command, new DocumentProtocolCommandMessage(DocumentProtocolOperation.DropCollection, "more").Encode())],
        [new((ProtocolMessageType)DocumentProtocolMessageType.Execute, DocumentProtocolExecuteMessage.Create("DELETE FROM items").Encode())],
    ];

    private sealed partial class HeaderReadStrategy : DocumentStorageStrategy
    {
        public override DocumentStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw new NotSupportedException();
        public override DocumentStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => OpenFiles(false, (data, journal, backup) => OpenExisting(databaseName, data, journal, backup, durability));
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => true;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => ["Sales"];
    }

    private static ValueTask<DocumentDatabaseEngine> BuildAsync(ImageStrategy strategy)
    {
        var builder = CreateBuilder();
        builder.Options.StorageStrategy = strategy;
        return builder.BuildAsync(CancellationToken.None);
    }

    private sealed partial class ImageStrategy : DocumentStorageStrategy
    {
        public override DocumentStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw new NotSupportedException();
        public override DocumentStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => OpenImage((data, journal, backup) => OpenExisting(databaseName, data, journal, backup, durability));
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => true;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => ["sales"];
    }

    private sealed partial class FailingStrategy : DocumentStorageStrategy
    {
        public override DocumentStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw _failure;
        public override DocumentStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw _failure;
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => _exists;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => _exists ? ["Sales"] : [];
    }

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
            return DocumentStorage.Create(files.Data, files.Journal, files.Backup, databaseName, _pause.Durability);
        }

        public override DocumentStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability) => throw new NotSupportedException();
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => false;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
