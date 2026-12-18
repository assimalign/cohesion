using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Checks the Blob System preview through the IDE host and Blob TCP client.
/// </summary>
public sealed class BlobStatisticsTests
{
    /// <summary>
    /// Opening the preview reads the current catalog, including empty containers and excluding manual names.
    /// </summary>
    /// <returns>The live statistics table check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Blob statistics: Should show current counts, sizes and UTC timestamps in listing order")]
    public async Task OpenPanel_ContainerStatistics_ShouldReadCurrentContainersAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = BlobDatabaseEngine.CreateBuilder("ide-blob-statistics");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke", database => database.AddContainer("files"))
            .AddServer(program.Configure).BuildAsync(token);
        var store = await engine.OpenDatabaseAsync("smoke", token);
        await using var writer = await store.CreateSessionAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Blob", await program.StartAsync(engine, token), token);
        await ide.InvokeAsync(database, "database.container.open", new JsonObject { ["name"] = "manual" }, cancellationToken: token);
        var system = (await ide.ChildrenAsync(database, token)).Last();
        var leaf = (await ide.ChildrenAsync(system, token)).ShouldHaveSingleItem();

        // Act
        var files = await writer.GetContainerAsync("files", token);
        await WriteBlobAsync(files, "first", 1024, token);
        var last = await WriteBlobAsync(files, "second", 512, token);
        var archive = await writer.CreateContainerAsync("Archive", token);
        var archived = await WriteBlobAsync(archive, "record", 17, token);
        await writer.CreateContainerAsync("empty", token);
        var panel = await ide.OpenAsync(leaf, "Show statistics", token);

        // Assert
        system.Label.ShouldBe("System");
        leaf.Label.ShouldBe("Container statistics");
        leaf.HasChildren.ShouldBeFalse();
        leaf.Actions.ShouldHaveSingleItem().IsDefault.ShouldBeTrue();
        panel.ModelIcon.ShouldBe("model.blob");
        var table = panel.Views.ShouldHaveSingleItem().ShouldBeOfType<TableView>();
        table.Columns.ShouldBe([new TableColumn("Container", "String"), new("Blobs", "Int64", TableColumnAlignment.Right),
            new("Total bytes", "Int64", TableColumnAlignment.Right), new("Size", "String", TableColumnAlignment.Right),
            new("Last modified", "DateTimeOffset")]);
        table.TotalRowCount.ShouldBe(3);
        table.Rows[0].ShouldBe(["Archive", "1", "17", "17 B", archived]);
        table.Rows[1].ShouldBe(["empty", "0", "0", "0 B", ""]);
        table.Rows[2].ShouldBe(["files", "2", "1536", "1.5 KB", last]);
    }

    /// <summary>
    /// The host reports a truncated preview without offering pages beyond the first hundred containers.
    /// </summary>
    /// <returns>The cap and truncation check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Blob statistics: Should truncate to the first 100 containers")]
    public async Task OpenPanel_OverOneHundredContainers_ShouldReportTruncationAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = BlobDatabaseEngine.CreateBuilder("ide-blob-limit");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke", database =>
        {
            for (int index = 100; index >= 0; index--)
            {
                database.AddContainer($"files-{index:D3}");
            }
        }).AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Blob", await program.StartAsync(engine, token), token);
        var system = (await ide.ChildrenAsync(database, token)).Last();
        var leaf = (await ide.ChildrenAsync(system, token)).ShouldHaveSingleItem();

        // Act
        var panel = await ide.OpenAsync(leaf, "Show statistics", token);

        // Assert
        var table = panel.Views.OfType<TableView>().ShouldHaveSingleItem();
        table.Rows.Select(row => row[0]).ShouldBe(Enumerable.Range(0, 100).Select(index => $"files-{index:D3}"));
        table.TotalRowCount.ShouldBe(101);
        table.HasMore.ShouldBeFalse();
        var warning = panel.Views.OfType<MessagesView>().ShouldHaveSingleItem().Items.ShouldHaveSingleItem();
        warning.Severity.ShouldBe(ToolMessageSeverity.Warning);
        warning.Text.ShouldContain("truncated", Case.Sensitive);
    }

    /// <summary>
    /// The client closes its connection for both a deleted container and an unrelated execution failure.
    /// </summary>
    /// <param name="deleted">Whether the failed container has disappeared from the catalog.</param>
    /// <returns>The reconnect and error discrimination check.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Blob statistics: Should skip only a confirmed deletion and continue on a new connection")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenPanel_StatisticsFailure_ShouldSkipOnlyDeletedContainersAsync(bool deleted)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Blob", listener.LocalEndpoint.ToString()!, token);
        var branch = ide.BranchAsync(database, token);
        using var client = await listener.AcceptTcpClientAsync(token);
        await using var first = new ProtocolChannel(client.GetStream(), BlobProtocol.Family);
        await StartAsync(first, token);
        await ListAsync(first, ["a", "b"], token);
        var leaf = (await ide.ChildrenAsync((await branch).Children.Last(), token)).ShouldHaveSingleItem();

        // Act
        var preview = ide.OpenAsync(leaf, "Show statistics", token);
        await ListAsync(first, ["a", "b"], token);
        var failed = await ReadAsync(first, BlobProtocolMessageType.GetContainerStatistics, token);
        BlobGetContainerStatisticsMessage.Decode(failed.Span).Container.ShouldBe("a");
        await first.Writer.WriteFrameAsync(new(ProtocolMessageType.Error,
            new ProtocolErrorMessage(ProtocolErrorCode.ExecutionFailure, "Cannot read a").Encode()), token);
        await first.Writer.FlushAsync(token);
        using var next = await listener.AcceptTcpClientAsync(token);
        await using var second = new ProtocolChannel(next.GetStream(), BlobProtocol.Family);
        await StartAsync(second, token);
        await ListAsync(second, deleted ? ["b"] : ["a", "b"], token);
        if (deleted)
        {
            var remaining = await ReadAsync(second, BlobProtocolMessageType.GetContainerStatistics, token);
            BlobGetContainerStatisticsMessage.Decode(remaining.Span).Container.ShouldBe("b");
            await second.Writer.WriteFrameAsync(new((ProtocolMessageType)BlobProtocolMessageType.ContainerStatistics,
                new BlobContainerStatisticsMessage(new()).Encode()), token);
            await CompleteAsync(second, 1, token);
        }

        // Assert
        var view = (await preview).Views.ShouldHaveSingleItem();
        if (deleted)
        {
            view.ShouldBeOfType<TableView>().Rows.ShouldHaveSingleItem()[0].ShouldBe("b");
        }
        else
        {
            var message = view.ShouldBeOfType<MessagesView>().Items.ShouldHaveSingleItem();
            message.Severity.ShouldBe(ToolMessageSeverity.Error);
            message.Text.ShouldContain("Cannot read a", Case.Sensitive);
        }
    }

    private static async Task StartAsync(ProtocolChannel channel, CancellationToken cancellationToken = default)
    {
        var startup = (await channel.Reader.ReadFrameAsync(cancellationToken)).ShouldNotBeNull();
        startup.Type.ShouldBe(ProtocolMessageType.Startup);
        var offer = ProtocolStartupMessage.Decode(startup.Payload.Span);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Authenticate, ReadOnlyMemory<byte>.Empty), cancellationToken);
        await channel.Writer.FlushAsync(cancellationToken);
        (await channel.Reader.ReadFrameAsync(cancellationToken)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.AuthenticateResponse);
        var agreement = channel.Negotiate(ProtocolVersion.Current, offer.Capabilities);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Ready, agreement.Encode()), cancellationToken);
        await channel.Writer.FlushAsync(cancellationToken);
    }

    private static async Task<ReadOnlyMemory<byte>> ReadAsync(ProtocolChannel channel, BlobProtocolMessageType type,
        CancellationToken cancellationToken = default)
    {
        var frame = (await channel.Reader.ReadFrameAsync(cancellationToken)).ShouldNotBeNull();
        frame.Type.ShouldBe((ProtocolMessageType)type);
        return frame.Payload;
    }

    private static async Task ListAsync(ProtocolChannel channel, string[] names, CancellationToken cancellationToken = default)
    {
        await ReadAsync(channel, BlobProtocolMessageType.ListContainers, cancellationToken);
        foreach (string name in names)
        {
            var row = new BlobContainerPropertiesMessage(new() { Name = name, Owner = "Adhoc" });
            await channel.Writer.WriteFrameAsync(new((ProtocolMessageType)BlobProtocolMessageType.ContainerProperties, row.Encode()), cancellationToken);
        }
        await CompleteAsync(channel, names.Length, cancellationToken);
    }

    private static async Task CompleteAsync(ProtocolChannel channel, int count, CancellationToken cancellationToken = default)
    {
        await channel.Writer.WriteFrameAsync(new((ProtocolMessageType)BlobProtocolMessageType.OperationComplete,
            new BlobOperationCompleteMessage(count).Encode()), cancellationToken);
        await channel.Writer.FlushAsync(cancellationToken);
    }

    private static async Task<string> WriteBlobAsync(BlobContainer container, string name, int size,
        CancellationToken cancellationToken = default)
    {
        await using (var stream = await container.OpenWriteAsync(name, cancellationToken: cancellationToken))
        {
            await stream.WriteAsync(new byte[size], cancellationToken);
        }
        var properties = (await container.GetPropertiesAsync(name, cancellationToken)).ShouldNotBeNull();
        return properties.ModifiedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    }
}
