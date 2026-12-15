using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Tests;

[Collection(nameof(BlobDatabaseEventSourceCollection))]
public sealed class BlobContainerListingServerTests
{
    private readonly ITestOutputHelper _output;

    public BlobContainerListingServerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container listing: The handshake database scopes ordered, owned rows")]
    public async Task ListContainers_MultipleDatabases_ShouldListOnlyTheHandshakeDatabaseInOrdinalOrder()
    {
        var token = TestTimeout.Token();
        var builder = BlobDatabaseEngine.CreateBuilder("container-wire");
        builder.AddDatabase("primary", database => database.AddContainer("Z"));
        builder.AddDatabase("other", database => database.AddContainer("only-other"));
        builder.AddDatabase("empty");
        var engine = await builder.BuildAsync(token);
        await using var harness = await BlobServerHarness.StartAsync(engine);
        var primary = await engine.OpenDatabaseAsync("primary", token);
        await using (var writer = await primary.CreateSessionAsync(token))
        {
            foreach (string name in new[] { "\uE000", "λ", "z", "\U00010000", "Å" })
            {
                await writer.CreateContainerAsync(name, token);
            }
        }

        await using var primaryPeer = await harness.DialAsync();
        await primaryPeer.HandshakeAsync("primary", containerListing: true);
        var rows = await ListAsync(primaryPeer);
        rows.Select(row => row.Name).ShouldBe(["Z", "z", "Å", "λ", "\U00010000", "\uE000"]);
        (rows[0].Owner, rows[0].OwningSchema).ShouldBe(("Schema", "primary"));
        rows.Skip(1).ShouldAllBe(row => row.Owner == "Adhoc" && row.OwningSchema == null);

        await using var otherPeer = await harness.DialAsync();
        await otherPeer.HandshakeAsync("other", containerListing: true);
        var other = (await ListAsync(otherPeer)).ShouldHaveSingleItem();
        (other.Name, other.Owner, other.OwningSchema).ShouldBe(("only-other", "Schema", "other"));

        await using var emptyPeer = await harness.DialAsync();
        await emptyPeer.HandshakeAsync("empty", containerListing: true);
        (await ListAsync(emptyPeer)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container listing: Uncommitted creates and drops stay private and host snapshots persist")]
    public async Task ListContainers_ConcurrentCreateAndDrop_ShouldReadTheServerSessionSnapshot()
    {
        var token = TestTimeout.Token();
        await using var harness = await BlobServerHarness.StartAsync();
        var database = await harness.Engine.OpenDatabaseAsync(BlobServerHarness.DatabaseName, token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var peer = await harness.DialAsync();
        await peer.HandshakeAsync(containerListing: true);
        var host = harness.Server.Sessions.ShouldHaveSingleItem().DatabaseSession.ShouldNotBeNull();
        await using var heldSnapshot = await host.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        await using var changes = await writer.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        await writer.CreateContainerAsync("new", token);
        await writer.DropContainerAsync(BlobServerHarness.ContainerName, token);
        await using var currentPeer = await harness.DialAsync();
        await currentPeer.HandshakeAsync(containerListing: true);

        (await ListAsync(currentPeer)).ShouldHaveSingleItem().Name.ShouldBe(BlobServerHarness.ContainerName);
        await changes.CommitAsync(token);
        (await ListAsync(currentPeer)).ShouldHaveSingleItem().Name.ShouldBe("new");
        (await ListAsync(peer)).ShouldHaveSingleItem().Name.ShouldBe(BlobServerHarness.ContainerName);
        await heldSnapshot.CommitAsync(token);
        (await ListAsync(peer)).ShouldHaveSingleItem().Name.ShouldBe("new");
    }

    [Theory(DisplayName = "Cohesion Test [Blob] - Container listing: Invalid requests fail with the terminal protocol code")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListContainers_WithoutCapabilityOrWithPayload_ShouldReturnProtocolViolation(bool negotiate)
    {
        await using var harness = await BlobServerHarness.StartAsync();
        await using var peer = await harness.DialAsync();
        await peer.HandshakeAsync(containerListing: negotiate);

        ReadOnlyMemory<byte> payload = negotiate ? "other"u8.ToArray() : ReadOnlyMemory<byte>.Empty;
        await peer.SendAsync(BlobProtocolMessageType.ListContainers, payload);

        var error = await peer.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(error.Payload.Span).Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        (await peer.ReadAsync()).ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Blob] - Container statistics: Unnegotiated or invalid requests fail at the protocol boundary")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetContainerStatistics_WithoutCapabilityOrWithMalformedPayload_ShouldReturnProtocolViolation(bool negotiate)
    {
        await using var harness = await BlobServerHarness.StartAsync();
        await using var peer = await harness.DialAsync();
        await peer.HandshakeAsync(containerListing: true, containerStatistics: negotiate);

        byte[] payload = new BlobGetContainerStatisticsMessage(BlobServerHarness.ContainerName).Encode();
        await peer.SendAsync(BlobProtocolMessageType.GetContainerStatistics, negotiate ? payload.AsMemory(0, payload.Length - 1) : payload);

        var error = await peer.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(error.Payload.Span).Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        (await peer.ReadAsync()).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container listing: Five thousand rows stream without reading ahead of a blocked write")]
    public async Task ListContainers_ManyContainers_ShouldStreamWithinServerAllocationBudget()
    {
        const int count = 5_000;
        const int measuredRows = count - 2;
        // The steady path costs 368 bytes per row. Allow 144 for pipe segments and runtime differences.
        const int bytesPerRow = 512;
        var token = TestTimeout.Token(60);
        var builder = BlobDatabaseEngine.CreateBuilder("many-containers");
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        builder.AddDatabase("app", database =>
        {
            for (int index = count - 1; index >= 0; index--)
            {
                database.AddContainer($"row-{index:D5}");
            }
        });
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.OpenDatabaseAsync("app", token);
        await using (var writer = await database.CreateSessionAsync(token))
        {
            var container = await writer.GetContainerAsync("row-00000", token);
            await using var first = await container.OpenWriteAsync("first", cancellationToken: token);
        }
        // Each frame flushes on write and again explicitly. Authenticate and Ready precede the rows.
        const int firstRowFlush = 6;
        const int secondRowFlush = firstRowFlush + 2;
        const int lastRowFlush = secondRowFlush + 2 * measuredRows;
        await using var listener = new BlockingOutputListener(blockedFlush: firstRowFlush, continueAfterRelease: true);
        await using var server = BlobDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(token);
        await using var peer = new BlobProtocolClient(await listener.Factory.ConnectAsync(listener.EndPoint, token));
        await peer.HandshakeAsync("app", containerListing: true);
        var transport = await listener.Accepted.WaitAsync(token);

        // The first row blocks and its continuation can move threads. From the second row on,
        // the non-pausing in-memory pipe writes synchronously. Sample on the writer itself
        // so a waiting reader, its assertions and unrelated work cannot charge the server.
        int writerThread = 0;
        bool sameThread = true;
        long start = 0;
        long? measured = null;
        transport.AfterFlush = flush =>
        {
            if (flush == secondRowFlush)
            {
                writerThread = Environment.CurrentManagedThreadId;
                start = GC.GetAllocatedBytesForCurrentThread();
            }
            else if (flush > secondRowFlush && flush <= lastRowFlush)
            {
                sameThread &= writerThread == Environment.CurrentManagedThreadId;
                if (flush == lastRowFlush) { measured = GC.GetAllocatedBytesForCurrentThread() - start; }
            }
        };

        long reads = database.Catalog.RecordReadCount;
        await peer.SendAsync(BlobProtocolMessageType.ListContainers);
        await transport.Blocked.WaitAsync(token);
        try
        {
            AssertRow((await peer.ReadAsync(token)).ShouldNotBeNull(), 0);
            (database.Catalog.RecordReadCount - reads).ShouldBeInRange(1, 3);
        }
        finally
        {
            transport.ReleaseOutput();
        }

        int rows = 1;
        while (true)
        {
            var frame = (await peer.ReadAsync(token)).ShouldNotBeNull();
            if (frame.Type == (ProtocolMessageType)BlobProtocolMessageType.OperationComplete)
            {
                BlobOperationCompleteMessage.Decode(frame.Payload.Span).Count.ShouldBe(count);
                break;
            }
            AssertRow(frame, rows);
            rows++;
        }
        rows.ShouldBe(count);
        sameThread.ShouldBeTrue("The server must stay on one thread between allocation samples.");
        long allocated = measured.ShouldNotBeNull();
        _output.WriteLine($"Server allocated {allocated} bytes for {measuredRows} rows.");
        allocated.ShouldBeLessThanOrEqualTo((long)measuredRows * bytesPerRow);

        static void AssertRow(ProtocolFrame frame, int index)
        {
            frame.Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.ContainerProperties);
            var properties = BlobContainerPropertiesMessage.Decode(frame.Payload.Span).Properties;
            properties.Name.ShouldBe($"row-{index:D5}");
            properties.Owner.ShouldBe("Schema");
            properties.OwningSchema.ShouldBe("app");
        }
    }

    private static async Task<IReadOnlyList<BlobContainerProperties>> ListAsync(BlobProtocolClient peer)
    {
        await peer.SendAsync(BlobProtocolMessageType.ListContainers);
        var rows = new List<BlobContainerProperties>();
        while (true)
        {
            var frame = (await peer.ReadAsync()).ShouldNotBeNull();
            if (frame.Type == (ProtocolMessageType)BlobProtocolMessageType.OperationComplete)
            {
                BlobOperationCompleteMessage.Decode(frame.Payload.Span).Count.ShouldBe(rows.Count);
                return rows;
            }
            frame.Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.ContainerProperties);
            rows.Add(BlobContainerPropertiesMessage.Decode(frame.Payload.Span).Properties);
        }
    }
}
