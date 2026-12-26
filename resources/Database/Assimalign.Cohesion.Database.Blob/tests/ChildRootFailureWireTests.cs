using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Blob.Tests;

public sealed class ChildRootFailureWireTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Wire: child failures carry a code and close the connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_ChildFailure_ShouldReturnCodedTerminalError(bool catalog)
    {
        // Arrange
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var harness = await BlobServerHarness.StartAsync(configureEngine: options =>
        {
            options.StorageStrategy = strategy;
            options.CheckpointInterval = TimeSpan.FromHours(1);
            options.PageWriteBackInterval = TimeSpan.FromHours(1);
            options.MaintenanceInterval = TimeSpan.FromHours(1);
        });
        harness.Engine.TryGetDatabase(BlobServerHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var embedded = await database!.CreateSessionAsync(CancellationToken.None);
        var files = await embedded.GetContainerAsync(BlobServerHarness.ContainerName, CancellationToken.None);
        await using (var upload = await files.OpenWriteAsync("one", cancellationToken: CancellationToken.None))
        { await upload.WriteAsync(new byte[1000], CancellationToken.None); }
        var storage = database.DataStorage;
        PageId content = storage.GetOwnerPages(1UL << 63).First();
        PageId metadata = storage.GetOwnerPages(0).First();
        PageId pageId = catalog ? metadata : content;
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();
        var faults = strategy.Faults(BlobServerHarness.DatabaseName);
        int capacity = storage.BufferPoolCapacity;
        storage.BufferPoolCapacity = 1;
        using (storage.PageManager.GetPage(catalog ? content : metadata)) { }
        storage.BufferPoolCapacity = capacity;
        faults.RottenPage = pageId;
        faults.WrapCorruption = _ => new StorageIOException("Injected device read failure.");
        Should.Throw<StorageIOException>(() => { using var probe = storage.PageManager.GetPage(pageId); });
        faults.RottenPageReads.ShouldBeGreaterThan(0);
        try
        {
            // Act: a deletion marks the metadata record of the blob. A content read may have sent
            // TransferStart before its first failing chunk.
            if (catalog) { await client.SendAsync(BlobProtocolMessageType.Delete, new BlobDeleteMessage(BlobServerHarness.ContainerName, "one").Encode()); }
            else { await client.SendAsync(BlobProtocolMessageType.Read, new BlobReadMessage(BlobServerHarness.ContainerName, "one").Encode()); }
            ProtocolFrame frame = default;
            string? code = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                frame = (await client.ReadAsync()).ShouldNotBeNull();
                if (frame.Type == ProtocolMessageType.Diagnostics)
                {
                    code = ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries.ShouldHaveSingleItem().Code;
                }
                if (frame.Type == ProtocolMessageType.Error) { break; }
            }
            frame.Type.ShouldBe(ProtocolMessageType.Error);
            var failure = ProtocolErrorMessage.Decode(frame.Payload.Span);

            // Assert
            failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            code.ShouldBe("CB06005");
            (await client.ReadAsync()).ShouldBeNull();
        }
        finally { faults.Clear(); }
        (await files.GetPropertiesAsync("one", CancellationToken.None)).ShouldNotBeNull();
    }
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Begin: storage failures are coded in process and terminal on the wire")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeginTransaction_StorageFailure_ShouldCodeAtBothBoundaries(bool rawIo)
    {
        // Arrange
        await using var harness = await BlobServerHarness.StartAsync();
        harness.Engine.TryGetDatabase(BlobServerHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var session = await database!.CreateSessionAsync(CancellationToken.None);
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();
        int attempts = 0;
        Exception cause = rawIo ? new System.IO.IOException("Injected begin device failure.") : new StorageIOException("Injected begin storage failure.");
        database.BeforeTransactionBegin = () => { Interlocked.Increment(ref attempts); throw cause; };

        // Act
        var embedded = await Should.ThrowAsync<DatabaseException>(() => session.BeginTransactionAsync(cancellationToken: CancellationToken.None).AsTask());
        await client.SendAsync(BlobProtocolMessageType.GetProperties, new BlobGetPropertiesMessage(BlobServerHarness.ContainerName, "one").Encode());
        var failure = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        database.BeforeTransactionBegin = null;

        // Assert
        attempts.ShouldBe(2);
        embedded.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB06005");
        embedded.InnerException.ShouldBeSameAs(cause);
        failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        client.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB06005");
        (await client.ReadAsync()).ShouldBeNull();
        (await session.GetContainerAsync(BlobServerHarness.ContainerName, CancellationToken.None)).Name.ShouldBe(BlobServerHarness.ContainerName);
    }

}
