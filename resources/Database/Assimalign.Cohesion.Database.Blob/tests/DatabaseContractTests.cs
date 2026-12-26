using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string storageCode = "CB06005";
    private const string offlineCode = "CB06002";
    private static string DataSet => "blob";
    private static long UnfinishedGeneration => 0;
    private static int PagesAtFirstCommit => 0;
    private static string CreationRefusalCode(bool absent, bool restartable)
        => absent && !restartable ? "CK06004" : "CB06004";

    private static ProtocolMessageFamily Family => BlobProtocol.Family;
    private static BlobDatabaseEngineBuilder CreateBuilder() => BlobDatabaseEngine.CreateBuilder("contracts");

    private static DatabaseServer CreateServer(BlobDatabaseEngine engine, InMemoryConnectionListener listener)
        => BlobDatabaseServer.Create(engine, new() { Listener = listener });

    private static async Task WriteDataAsync(BlobDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        var container = await session.CreateContainerAsync("items");
        await using var stream = await container.OpenWriteAsync("seven");
        stream.WriteByte(7);
    }

    private static async Task WriteUnfinishedAsync(BlobDatabase database, BlobDatabaseSession session, int number)
    {
        var container = await session.GetContainerAsync("items");
        await using var stream = await container.OpenWriteAsync($"pending-{number}");
        stream.WriteByte((byte)number);
    }

    private static async Task<int> ReadDataAsync(BlobDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        var container = await session.GetContainerAsync("items");
        await using var stream = await container.OpenReadAsync("seven");
        return stream.ReadByte();
    }

    // Whether the session ends after a failed request.
    private static bool EndsAfterFailure => true;

    private static void AddPrincipals(BlobDatabaseBuilder database, DeclaredPrincipal[] principals)
    {
        foreach (var principal in principals)
        {
            database.AddPrincipal(principal.Name, principal.Role, principal.Choose);
        }
    }

    private static bool EndsResponse(ProtocolMessageType type) => type is ProtocolMessageType.Error
        or (ProtocolMessageType)BlobProtocolMessageType.OperationComplete or (ProtocolMessageType)BlobProtocolMessageType.TransferComplete;

    // Only Documents has a frame of its own for a failed request.
    private static (ProtocolErrorCode Code, string? Diagnostic, string Message)? DecodeFailure(ProtocolFrame frame) => null;

    // Every kind of request that a client can send, in an order in which all of them succeed.
    private static ProtocolFrame[][] Requests =>
    [
        [new((ProtocolMessageType)BlobProtocolMessageType.Read, new BlobReadMessage("items", "seven").Encode()),
            new((ProtocolMessageType)BlobProtocolMessageType.ChunkAcknowledgement, new BlobChunkAcknowledgementMessage(1).Encode())],
        [new((ProtocolMessageType)BlobProtocolMessageType.Write, new BlobWriteMessage("items", "eight").Encode()),
            new((ProtocolMessageType)BlobProtocolMessageType.TransferStart, new BlobTransferStartMessage(0).Encode()),
            new((ProtocolMessageType)BlobProtocolMessageType.TransferComplete, new BlobTransferCompleteMessage(0).Encode())],
        [new((ProtocolMessageType)BlobProtocolMessageType.GetProperties, new BlobGetPropertiesMessage("items", "seven").Encode())],
        [new((ProtocolMessageType)BlobProtocolMessageType.List, new BlobListMessage("items").Encode())],
        [new((ProtocolMessageType)BlobProtocolMessageType.ListContainers, new BlobListContainersMessage().Encode())],
        [new((ProtocolMessageType)BlobProtocolMessageType.GetContainerStatistics, new BlobGetContainerStatisticsMessage("items").Encode())],
        [new((ProtocolMessageType)BlobProtocolMessageType.Delete, new BlobDeleteMessage("items", "seven").Encode())],
    ];

    private sealed partial class HeaderReadStrategy : BlobStorageStrategy
    {
        public override BlobStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw new NotSupportedException();
        public override BlobStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => OpenFiles(false, (data, journal, backup) => OpenExisting(data, journal, backup, durability));
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => true;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => ["Sales"];
    }

    private static ValueTask<BlobDatabaseEngine> BuildAsync(ImageStrategy strategy)
    {
        var builder = CreateBuilder();
        builder.Options.StorageStrategy = strategy;
        return builder.BuildAsync(CancellationToken.None);
    }

    private sealed partial class ImageStrategy : BlobStorageStrategy
    {
        public override BlobStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw new NotSupportedException();
        public override BlobStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => OpenImage((data, journal, backup) => OpenExisting(data, journal, backup, durability));
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => true;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => ["sales"];
    }

    private sealed partial class FailingStrategy : BlobStorageStrategy
    {
        public override BlobStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw _failure;
        public override BlobStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability)
            => throw _failure;
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => _exists;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => _exists ? ["Sales"] : [];
    }

    private sealed class PausedStrategy : BlobStorageStrategy
    {
        private readonly CreatePause _pause;

        internal PausedStrategy(CreatePause pause)
        {
            _pause = pause;
        }

        public override BlobStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
        {
            var files = _pause.OpenFiles();
            return BlobStorage.Create(files.Data, files.Journal, files.Backup, databaseName, _pause.Durability);
        }

        public override BlobStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability) => throw new NotSupportedException();
        public override void DropStorage(DatabaseName databaseName) => throw new NotSupportedException();
        public override bool StorageExists(DatabaseName databaseName) => false;
        public override IEnumerable<DatabaseName> GetDatabaseNames() => [];
    }
}
