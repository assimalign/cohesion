using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class BlobContainerHostingTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Blob declarations: A hosted server serves a declared container at startup")]
    public async Task StartAsync_WithDeclaredBlobContainers_ShouldServeUploadsAndDownloads()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var listener = new InMemoryConnectionListener();
        var builder = DatabaseApplication.CreateBuilder();
        builder.Services.AddBlob("BookstoreBlobEngine", engine =>
        {
            engine.AddDatabase("OrdersBlob", database =>
            {
                database.AddContainer("OrdersBlobContainer1");
                database.AddContainer("OrdersBlobContainer2");
            });
            engine.AddServer(server => server.Listener = listener);
        });

        await using var application = builder.Build();
        await ((IHost)application).StartAsync(token);
        await using var transport = await listener.CreateFactory().ConnectAsync(listener.EndPoint, token);
        await using var channel = new ProtocolChannel(transport.AsStream(), BlobProtocol.Family);
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, "OrdersBlob", "bookstore")
        {
            Capabilities = ["blob.container-list"],
        };
        await WriteAsync(channel, ProtocolMessageType.Startup, startup.Encode(), token);
        (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.Authenticate);
        await WriteAsync(channel, ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty, token);
        var ready = await ReadAsync(channel, token);
        ready.Type.ShouldBe(ProtocolMessageType.Ready);
        channel.SetAgreement(ProtocolReadyMessage.Decode(ready.Payload.Span));

        const string container = "OrdersBlobContainer1";
        const string name = "invoice";
        byte[] content = "book order"u8.ToArray();
        using var source = new MemoryStream(content);
        await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.Write, new BlobWriteMessage(container, name).Encode(), token);
        (await BlobProtocolTransfer.SendAsync(channel, source, new BlobTransferStartMessage(content.Length), token)).ShouldBe(content.Length);
        var published = await ReadAsync(channel, token);
        published.Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.TransferComplete);
        BlobTransferCompleteMessage.Decode(published.Payload.Span).Length.ShouldBe(content.Length);

        await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.ListContainers, new BlobListContainersMessage().Encode(), token);
        foreach (string expected in new[] { container, "OrdersBlobContainer2" })
        {
            var frame = await ReadAsync(channel, token);
            frame.Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.ContainerProperties);
            var row = BlobContainerPropertiesMessage.Decode(frame.Payload.Span).Properties;
            (row.Name, row.Owner, row.OwningSchema).ShouldBe((expected, "Schema", "OrdersBlob"));
        }
        var complete = await ReadAsync(channel, token);
        complete.Type.ShouldBe((ProtocolMessageType)BlobProtocolMessageType.OperationComplete);
        BlobOperationCompleteMessage.Decode(complete.Payload.Span).Count.ShouldBe(2);

        using var destination = new MemoryStream();
        await WriteAsync(channel, (ProtocolMessageType)BlobProtocolMessageType.Read, new BlobReadMessage(container, name).Encode(), token);
        await BlobProtocolTransfer.ReceiveAsync(channel, destination, token);
        destination.ToArray().ShouldBe(content);
        await WriteAsync(channel, ProtocolMessageType.Terminate, ReadOnlyMemory<byte>.Empty, token);
        await ((IHost)application).StopAsync(token);
    }

    private static async ValueTask<ProtocolFrame> ReadAsync(ProtocolChannel channel, CancellationToken token)
        => (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();

    private static async ValueTask WriteAsync(ProtocolChannel channel, ProtocolMessageType type, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        await channel.Writer.WriteFrameAsync(new(type, payload), token);
        await channel.Writer.FlushAsync(token);
    }
}
