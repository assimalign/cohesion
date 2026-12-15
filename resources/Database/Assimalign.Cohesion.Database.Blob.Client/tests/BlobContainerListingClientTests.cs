using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Client.Tests;

[Collection(nameof(BlobClientEventSourceCollection))]
public sealed class BlobContainerListingClientTests
{
    private readonly ITestOutputHelper _output;

    public BlobContainerListingClientTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Client] - Container listing: Upload, ordered listing and download share a connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetContainersAsync_CompletedListing_ShouldLeaveTheConnectionReusable(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await BlobClientTestHarness.StartAsync(token, tcp);
        await harness.Session.CreateContainerAsync("Files", token);
        await harness.Session.CreateContainerAsync("λ", token);
        await using var connection = await harness.Client.ConnectAsync(token);
        var transport = harness.Factory.LastConnection.ShouldNotBeNull();
        using var source = new MemoryStream("image"u8.ToArray());
        (await connection.UploadAsync("files", "cover", source, cancellationToken: token)).ShouldBe(5L);

        var containers = new List<string>();
        await foreach (var row in connection.GetContainersAsync(token))
        {
            containers.Add(row.Name);
            (row.Owner, row.OwningSchema).ShouldBe(("Adhoc", (string?)null));
        }
        containers.ShouldBe(["Files", "files", "λ"]);
        connection.IsOpen.ShouldBeTrue();
        await using (var download = await connection.DownloadAsync("files", "cover", token))
        {
            using var copy = new MemoryStream();
            await download.CopyToAsync(copy, token);
            copy.ToArray().ShouldBe("image"u8.ToArray());
        }

        await connection.DisposeAsync();
        await using var rentedAgain = await harness.Client.ConnectAsync(token);
        harness.Factory.LastConnection.ShouldBeSameAs(transport);
        (await rentedAgain.GetPropertiesAsync("files", "cover", token))?.Length.ShouldBe(5L);
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Client] - Container listing: Mid-stream cancellation and failures discard an incomplete connection")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "error")]
    [InlineData(true, "error")]
    [InlineData(false, "wrong-count")]
    [InlineData(true, "wrong-count")]
    [InlineData(false, "abandon")]
    [InlineData(true, "abandon")]
    public async Task GetContainersAsync_IncompleteListing_ShouldSurfaceFailureAndReturnTheLease(bool tcp, string outcome)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var token = timeout.Token;
        await using var listener = await ListenAsync(tcp, token);
        var factory = new RecordingConnectionFactory(CreateFactory(listener));
        await using var client = CreateClient(listener, factory);
        var firstSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task peer = ServeAsync(listener, BlobProtocol.Family, async channel =>
        {
            await ExpectListingAsync(channel, token);
            await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.ContainerProperties, EncodeRow("first"), token);
            firstSent.SetResult();
            await firstDelivered.Task.WaitAsync(token);
            if (outcome == "error")
            {
                await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Error,
                    new ProtocolErrorMessage(ProtocolErrorCode.ExecutionFailure, "Injected listing failure after one row.").Encode()), token);
            }
            else if (outcome == "wrong-count")
            {
                await channel.Writer.WriteFrameAsync(new((ProtocolMessageType)BlobProtocolMessageType.OperationComplete,
                    new BlobOperationCompleteMessage(2).Encode()), token);
            }
            await finished.Task.WaitAsync(token);
        }, token);

        await using var connection = await client.ConnectAsync(token);
        var firstTransport = factory.LastConnection.ShouldNotBeNull();
        try
        {
            await using var listing = connection.GetContainersAsync().GetAsyncEnumerator(cancellation.Token);
            (await listing.MoveNextAsync()).ShouldBeTrue();
            listing.Current.Name.ShouldBe("first");
            await firstSent.Task.WaitAsync(token);
            firstDelivered.SetResult();
            if (outcome == "cancel")
            {
                cancellation.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(async () => await listing.MoveNextAsync());
            }
            else if (outcome != "abandon")
            {
                var exception = await Should.ThrowAsync<BlobClientException>(async () => await listing.MoveNextAsync());
                if (outcome == "error")
                {
                    exception.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
                    exception.Message.ShouldBe("Injected listing failure after one row.");
                }
                else
                {
                    exception.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
                    exception.Message.ShouldContain("completion count", Case.Sensitive);
                }
            }
        }
        finally
        {
            finished.TrySetResult();
        }
        await peer.WaitAsync(token);

        connection.IsOpen.ShouldBeFalse();
        Task nextPeer = ServeAsync(listener, BlobProtocol.Family, async channel =>
        {
            (await ReadAsync(channel, token)).Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.GetProperties);
            await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.OperationComplete,
                new BlobOperationCompleteMessage(0).Encode(), token);
        }, token);
        await using var next = await client.ConnectAsync(token);
        (await next.GetPropertiesAsync("files", "missing", token)).ShouldBeNull();
        factory.LastConnection.ShouldNotBeSameAs(firstTransport);
        await nextPeer.WaitAsync(token);
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Client] - Container listing: An already-canceled exchange follows the Blob lease rule")]
    public async Task GetContainersAsync_AlreadyCanceled_ShouldReturnTheConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await BlobClientTestHarness.StartAsync(timeout.Token);
        await using var connection = await harness.Client.ConnectAsync(timeout.Token);
        await using var listing = connection.GetContainersAsync(new CancellationToken(canceled: true)).GetAsyncEnumerator();

        await Should.ThrowAsync<OperationCanceledException>(async () => await listing.MoveNextAsync());

        connection.IsOpen.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Client] - Container operations: Old peers receive only negotiated requests")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetContainerMetadata_OldPeer_ShouldRefuseLocallyAndLeaveOtherExchangesUsable(bool tcp, bool listsContainers)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = await ListenAsync(tcp, token);
        await using var client = CreateClient(listener, CreateFactory(listener));
        var oldFamily = listsContainers
            ? new ProtocolMessageFamily("Blob", [new ProtocolCapability("blob.container-list", 75, 76)], null,
                64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76)
            : new ProtocolMessageFamily("Blob", 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74);
        Task peer = ServeAsync(listener, oldFamily, async channel =>
        {
            if (listsContainers)
            {
                await ExpectListingAsync(channel, token);
                await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.OperationComplete,
                    new BlobOperationCompleteMessage(0).Encode(), token);
            }
            var request = await ReadAsync(channel, token);
            request.Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.GetProperties);
            BlobGetPropertiesMessage.Decode(request.Payload.Span).ShouldBe(new("files", "old-object"));
            await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.OperationComplete,
                new BlobOperationCompleteMessage(0).Encode(), token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        var statisticsError = await Should.ThrowAsync<BlobClientException>(() => connection.GetContainerStatisticsAsync("files", token).AsTask());
        statisticsError.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        statisticsError.IsCapabilityMissing.ShouldBeTrue();
        connection.IsOpen.ShouldBeTrue();

        if (listsContainers)
        {
            await using var rows = connection.GetContainersAsync(token).GetAsyncEnumerator();
            (await rows.MoveNextAsync()).ShouldBeFalse();
        }
        else
        {
            var listingError = await Should.ThrowAsync<BlobClientException>(async () =>
            {
                await foreach (var _ in connection.GetContainersAsync(token)) { }
            });
            listingError.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            listingError.IsCapabilityMissing.ShouldBeTrue();
            listingError.Message.ShouldStartWith("CB07001:", Case.Sensitive);
        }

        connection.IsOpen.ShouldBeTrue();
        (await connection.GetPropertiesAsync("files", "old-object", token)).ShouldBeNull();
        await peer.WaitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Client] - Container statistics: Unconfirmed responses discard the connection")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetContainerStatisticsAsync_IncompleteResponse_ShouldFailAndClose(bool tcp, bool cancel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var token = timeout.Token;
        await using var listener = await ListenAsync(tcp, token);
        await using var client = CreateClient(listener, CreateFactory(listener));
        var responseSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePeer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task peer = ServeAsync(listener, BlobProtocol.Family, async channel =>
        {
            var request = await ReadAsync(channel, token);
            request.Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.GetContainerStatistics);
            BlobGetContainerStatisticsMessage.Decode(request.Payload.Span).Container.ShouldBe("files");
            await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.ContainerStatistics,
                new BlobContainerStatisticsMessage(new()).Encode(), token);
            responseSent.SetResult();
            if (!cancel)
            {
                await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.OperationComplete,
                    new BlobOperationCompleteMessage(0).Encode(), token);
            }
            await releasePeer.Task.WaitAsync(token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        try
        {
            var pending = connection.GetContainerStatisticsAsync("files", cancellation.Token).AsTask();
            await responseSent.Task.WaitAsync(token);
            if (cancel)
            {
                pending.IsCompleted.ShouldBeFalse();
                cancellation.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(() => pending);
            }
            else
            {
                var error = await Should.ThrowAsync<BlobClientException>(() => pending);
                error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
                error.IsCapabilityMissing.ShouldBeFalse();
            }
            connection.IsOpen.ShouldBeFalse();
        }
        finally
        {
            releasePeer.SetResult();
            await peer.WaitAsync(token);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Client] - Blob listing: An absent container still fails and closes the connection")]
    public async Task GetBlobsAsync_MissingContainer_ShouldReturnExecutionFailureAndClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await BlobClientTestHarness.StartAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);

        var error = await Should.ThrowAsync<BlobClientException>(async () =>
        {
            await foreach (var _ in connection.GetBlobsAsync("missing", cancellationToken: token)) { }
        });

        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Message.ShouldStartWith("CB01001:", Case.Sensitive);
        connection.IsOpen.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Client] - Container listing: Five thousand rows stream within the client allocation ceiling")]
    public async Task GetContainersAsync_ManyContainers_ShouldYieldBeforeCompletionWithinClientAllocationBudget()
    {
        const int count = 5_000;
        // About 210 bytes per row including the bounded channel. Allow for producer/consumer scheduling.
        const int bytesPerRow = 352;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = await ListenAsync(tcp: false, token);
        await using var client = CreateClient(listener, CreateFactory(listener));
        var payloads = new byte[count][];
        for (int index = 0; index < count; index++)
        {
            payloads[index] = EncodeRow($"row-{index:D5}");
        }
        var firstDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task peer = ServeAsync(listener, BlobProtocol.Family, async channel =>
        {
            await ExpectListingAsync(channel, token);
            await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.ContainerProperties, payloads[0], token);
            await firstDelivered.Task.WaitAsync(token);
            for (int index = 1; index < count; index++)
            {
                await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.ContainerProperties, payloads[index], token);
            }
            await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.OperationComplete, new BlobOperationCompleteMessage(count).Encode(), token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        long start = 0;
        int rows = 0;
        await foreach (var row in connection.GetContainersAsync(token))
        {
            if (row.Name.Length != 9 || !row.Name.StartsWith("row-", StringComparison.Ordinal) ||
                !int.TryParse(row.Name.AsSpan(4), out int index) || index != rows || row.Owner != "Adhoc" || row.OwningSchema != null)
            {
                throw new InvalidDataException($"Unexpected row at index {rows}: {row.Name}.");
            }
            if (++rows == 1)
            {
                firstDelivered.SetResult();
                // The in-memory pipe can hold the rest of the script. Wait for the writer to
                // finish before counting both the client worker and the consumer across threads.
                await peer.WaitAsync(token);
                start = GC.GetTotalAllocatedBytes(precise: true);
            }
        }
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - start;

        rows.ShouldBe(count);
        const int remainingRows = count - 1;
        _output.WriteLine($"Client allocated {allocated} bytes while consuming {remainingRows} remaining rows.");
        allocated.ShouldBeLessThanOrEqualTo((long)remainingRows * bytesPerRow);
    }

    private static async Task<IDuplexConnectionListener> ListenAsync(bool tcp, CancellationToken token)
    {
        IDuplexConnectionListener listener = tcp
            ? TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0))
            : new InMemoryConnectionListener();
        await listener.BindAsync(token);
        return listener;
    }

    private static IDuplexConnectionFactory CreateFactory(IDuplexConnectionListener listener)
        => listener is InMemoryConnectionListener inMemory ? inMemory.CreateFactory() : new TcpConnectionFactory();

    private static BlobClient CreateClient(IDuplexConnectionListener listener, IDuplexConnectionFactory factory)
        => BlobClient.Create(new BlobClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "app", Principal = "tester", EndPoint = listener.EndPoint, MaxPoolSize = 1 },
            ConnectionFactory = factory,
        });

    private static async Task ServeAsync(IDuplexConnectionListener listener, ProtocolMessageFamily family,
        Func<ProtocolChannel, Task> exchange, CancellationToken token)
    {
        await using var transport = await listener.AcceptAsync(token);
        await using var channel = new ProtocolChannel(transport.AsStream(), family);
        var request = await ReadAsync(channel, token);
        request.Type.ShouldBe(ProtocolMessageType.Startup);
        var startup = ProtocolStartupMessage.Decode(request.Payload.Span);
        startup.Capabilities.ShouldContain("blob.container-list");
        startup.Capabilities.ShouldContain("blob.container-statistics");
        await WriteAsync(channel, ProtocolMessageType.Authenticate, ReadOnlyMemory<byte>.Empty, token);
        (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.AuthenticateResponse);
        var ready = channel.Negotiate(ProtocolVersion.Current, startup.Capabilities);
        await WriteAsync(channel, ProtocolMessageType.Ready, ready.Encode(), token);
        await exchange(channel);
    }

    private static async Task ExpectListingAsync(ProtocolChannel channel, CancellationToken token)
    {
        var request = await ReadAsync(channel, token);
        request.Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.ListContainers);
        request.Payload.IsEmpty.ShouldBeTrue();
    }

    private static byte[] EncodeRow(string name)
        => new BlobContainerPropertiesMessage(new() { Name = name, Owner = "Adhoc" }).Encode();

    private static async ValueTask<ProtocolFrame> ReadAsync(ProtocolChannel channel, CancellationToken token)
        => (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();

    private static async ValueTask WriteAsync(ProtocolChannel channel, ProtocolMessageType type, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        await channel.Writer.WriteFrameAsync(new(type, payload), token);
        await channel.Writer.FlushAsync(token);
    }
}
