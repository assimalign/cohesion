using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string storageCode = "CV06105";
    private const string offlineCode = "CV06102";
    private static string DataSet => "keyvalue";
    private static long UnfinishedGeneration => 1;
    private static int PagesAtFirstCommit => 3;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => absent && !restartable ? "CK06004" : restartable ? "CV06106" : "CV06104";

    private static ProtocolMessageFamily Family => KeyValueProtocol.Family;
    private static KeyValueDatabaseEngineBuilder CreateBuilder() => KeyValueDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(KeyValueDatabaseEngine engine, InMemoryConnectionListener listener)
        => KeyValueDatabaseServer.Create(engine, new() { Listener = listener });

    private static async Task WriteDataAsync(KeyValueDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await database.PutAsync(session, new byte[] { 1 }, new byte[] { 7 });
    }

    private static async Task WriteUnfinishedAsync(KeyValueDatabase database, KeyValueDatabaseSession session, int number)
    {
        await database.PutAsync(session, new byte[] { (byte)number }, new byte[] { (byte)number });
    }

    private static async Task<int> ReadDataAsync(KeyValueDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        var entry = await database.GetAsync(session, new byte[] { 1 });
        return entry.ShouldNotBeNull().Value.ToArray().ShouldHaveSingleItem();
    }

    // Whether the session ends after a failed request.
    private static bool EndsAfterFailure => false;

    private static void AddPrincipals(KeyValueDatabaseBuilder database, DeclaredPrincipal[] principals)
    {
        foreach (var principal in principals)
        {
            database.AddPrincipal(principal.Name, principal.Role, principal.Choose);
        }
    }

    private static bool EndsResponse(ProtocolMessageType type) => type is ProtocolMessageType.Error or (ProtocolMessageType)KeyValueProtocolMessageType.ResultComplete;

    // Only Documents has a frame of its own for a failed request.
    private static (ProtocolErrorCode Code, string? Diagnostic, string Message)? DecodeFailure(ProtocolFrame frame) => null;

    // Every kind of request that a client can send, in an order in which all of them succeed.
    private static ProtocolFrame[][] Requests =>
    [
        [new((ProtocolMessageType)KeyValueProtocolMessageType.ListFunctions, new KeyValueListFunctionsMessage().Encode())],
        [new((ProtocolMessageType)KeyValueProtocolMessageType.Statistics, new KeyValueStatisticsMessage().Encode())],
        [new((ProtocolMessageType)KeyValueProtocolMessageType.Execute, new ProtocolExecuteMessage("DELETE @k",
            new Dictionary<string, byte[]> { ["k"] = DatabaseValueCodec.EncodeComponent(new byte[] { 1 }) }).Encode())],
    ];

    private sealed partial class HeaderReadStrategy : KeyValueStorageStrategy
    {
        public override KeyValueStorage CreateStorage(string databaseName) => throw new NotSupportedException();
        public override KeyValueStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
            => OpenFiles(false, (data, journal, backup) => OpenExisting(databaseName, data, journal, backup, null, resume, cancellationToken));
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => true;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => ["Sales"];
    }

    private sealed partial class FailingStrategy : KeyValueStorageStrategy
    {
        public override KeyValueStorage CreateStorage(string databaseName) => throw _failure;
        public override KeyValueStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default) => throw _failure;
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => _exists;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => _exists ? ["Sales"] : [];
    }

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
            return KeyValueStorage.Create(files.Data, files.Journal, files.Backup, databaseName, _pause.Durability);
        }

        public override KeyValueStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => false;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
