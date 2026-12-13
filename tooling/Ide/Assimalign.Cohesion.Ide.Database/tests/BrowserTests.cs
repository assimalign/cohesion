using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.KeyValuePair;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Checks the two non-query models through the same forms and commands the IDE submits.
/// </summary>
public sealed class BrowserTests
{
    /// <summary>
    /// A stale write must leave both the stored value and its ETag intact.
    /// </summary>
    /// <returns>The end-to-end key browser check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Browse keys: Prefix scans and ETag checks should preserve the winning value")]
    public async Task Invoke_KeyBrowser_ShouldScanGetAndApplyConditionalChangesAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = KeyValueDatabaseEngine.CreateBuilder("ide-keys");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("KeyValue", await program.StartAsync(engine, token), token);
        var browser = await ide.OpenAsync(database, "Browse keys", token);
        var scan = browser.Views.OfType<FormView>().Single(form => form.CommandId.ToString() == "database.key.scan");
        string value = new('a', 500);
        var filter = new JsonObject { ["prefix"] = "user:", ["limit"] = 3, ["encoding"] = "text" };

        // Act
        var put = await ide.InvokeAsync(database, "database.key.put", new JsonObject
        {
            ["key"] = "user:1", ["value"] = value, ["condition"] = "ifAbsent", ["encoding"] = "text"
        }, cancellationToken: token);
        var binary = await ide.InvokeAsync(database, "database.key.put", new JsonObject
        {
            ["key"] = "0xFF00", ["value"] = "00 FF", ["condition"] = "always", ["encoding"] = "hex"
        }, cancellationToken: token);
        var page = await ide.InvokeAsync(database, scan.CommandId, filter, browser.Id, token);
        var row = page.Panel.ShouldNotBeNull().Views.OfType<TableView>().Single().Rows.ShouldHaveSingleItem();
        long etag = long.Parse(row[3], CultureInfo.InvariantCulture);
        var stale = await ide.InvokeAsync(database, "database.key.put", new JsonObject
        {
            ["key"] = "user:1", ["value"] = "stale", ["condition"] = "ifETagMatches", ["etag"] = etag + 1
        }, cancellationToken: token);
        var get = await ide.InvokeAsync(database, "database.key.get",
            new JsonObject { ["key"] = "user:1" }, cancellationToken: token);
        var swapped = await ide.InvokeAsync(database, "database.key.put", new JsonObject
        {
            ["key"] = "user:1", ["value"] = "updated", ["condition"] = "ifETagMatches", ["etag"] = row[3]
        }, cancellationToken: token);
        var staleDelete = await ide.InvokeAsync(database, "database.key.delete",
            new JsonObject { ["key"] = "user:1", ["etag"] = row[3] }, cancellationToken: token);
        var delete = await ide.InvokeAsync(database, "database.key.delete",
            new JsonObject { ["key"] = "user:1" }, cancellationToken: token);
        var after = await ide.InvokeAsync(database, scan.CommandId, filter, browser.Id, token);
        var hex = await ide.InvokeAsync(database, scan.CommandId, new JsonObject { ["encoding"] = "hex" }, browser.Id, token);

        // Assert
        put.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Info);
        binary.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Info);
        page.Panel.Id.ShouldBe(browser.Id);
        row[0].ShouldBe("user:1");
        row[1].Length.ShouldBeLessThan(value.Length);
        row[2].ShouldBe("500");
        stale.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Warning);
        var properties = get.Panel.ShouldNotBeNull().Views.OfType<PropertiesView>().Single().Items;
        properties.Single(item => item.Name == "Value").Value.ShouldBe(value);
        properties.Single(item => item.Name == "ETag").Value.ShouldBe(row[3]);
        swapped.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Info);
        staleDelete.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Warning);
        delete.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Info);
        after.Panel.ShouldNotBeNull().Views.OfType<TableView>().Single().Rows.ShouldBeEmpty();
        var bytes = hex.Panel.ShouldNotBeNull().Views.OfType<TableView>().Single().Rows.ShouldHaveSingleItem();
        bytes[0].ShouldBe("0xFF00");
        bytes[1].ShouldBe("0x00FF");
    }

    /// <summary>
    /// A preexisting container appears only after explicit opening. Transfers use local paths
    /// selected by the shell and preserve an existing destination until overwrite is requested.
    /// </summary>
    /// <returns>The end-to-end blob browser check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Browse blobs: Transfers should round trip bytes and respect overwrite")]
    public async Task Invoke_BlobBrowser_ShouldOpenTransferListInspectAndDeleteAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = BlobDatabaseEngine.CreateBuilder("ide-blobs");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        var store = await engine.OpenDatabaseAsync("smoke", token);
        await using (var session = await store.CreateSessionAsync(token))
        {
            await session.CreateContainerAsync("wire", token);
        }

        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Blob", await program.StartAsync(engine, token), token);
        (await ide.ChildrenAsync(database, token)).ShouldBeEmpty();
        var panel = await ide.OpenAsync(database, "Open a container by name", token);
        var open = panel.Views.OfType<FormView>().Single().CommandId;
        var opened = await ide.InvokeAsync(database, open, new JsonObject { ["name"] = "wire" }, panel.Id, token);
        opened.ChangedNodes.ShouldNotBeNull().ShouldContain(database.Id);
        var container = (await ide.ChildrenAsync(database, token)).ShouldHaveSingleItem();
        container.Label.ShouldBe("wire");
        var browser = await ide.OpenAsync(container, "Browse blobs", token);
        var list = browser.Views.OfType<FormView>().Single(form => form.CommandId.ToString() == "database.blob.list");
        const string name = "docs/sample.bin";
        const string type = "application/octet-stream";
        var payload = new byte[131_073];
        new Random(42).NextBytes(payload);
        string source = Path.Combine(program.RootPath, "source.bin");
        string target = Path.Combine(program.RootPath, "target.bin");
        await File.WriteAllBytesAsync(source, payload, token);

        // Act
        var upload = await ide.InvokeAsync(container, "database.blob.upload", new JsonObject { ["name"] = name }, browser.Id, token);
        var sender = upload.Panel.ShouldNotBeNull().Views.OfType<FileTransferView>().Single();
        var uploaded = await ide.InvokeAsync(container, sender.CommandId, new JsonObject
        {
            ["name"] = name, ["path"] = source, ["contentType"] = type
        }, browser.Id, token);
        var uploadProgress = ide.LastProgress;
        var items = await ide.InvokeAsync(container, list.CommandId, new JsonObject { ["prefix"] = "docs/" }, browser.Id, token);
        var filtered = await ide.InvokeAsync(container, list.CommandId, new JsonObject { ["prefix"] = "other/" }, browser.Id, token);
        var metadata = await ide.InvokeAsync(container, "database.blob.properties", new JsonObject { ["name"] = name }, browser.Id, token);
        var download = await ide.InvokeAsync(container, "database.blob.download", new JsonObject { ["name"] = name }, browser.Id, token);
        var receiver = download.Panel.ShouldNotBeNull().Views.OfType<FileTransferView>().Single();
        var arguments = new JsonObject { ["name"] = name, ["path"] = target };
        var downloaded = await ide.InvokeAsync(container, receiver.CommandId, arguments, browser.Id, token);
        var downloadProgress = ide.LastProgress;
        byte[] copy = await File.ReadAllBytesAsync(target, token);
        await File.WriteAllTextAsync(target, "local edits", token);
        var refused = await ide.InvokeAsync(container, receiver.CommandId, arguments, browser.Id, token);
        string preserved = await File.ReadAllTextAsync(target, token);
        arguments["overwrite"] = true;
        await ide.InvokeAsync(container, receiver.CommandId, arguments, browser.Id, token);
        var deleted = await ide.InvokeAsync(container, "database.blob.delete", new JsonObject { ["name"] = name }, browser.Id, token);
        var after = await ide.InvokeAsync(container, list.CommandId, new JsonObject(), browser.Id, token);

        // Assert
        ide.Changes.ShouldBeEmpty();
        sender.Direction.ShouldBe(FileTransferDirection.Upload);
        uploaded.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Info);
        uploadProgress.ShouldNotBeNull().Completed.ShouldBe(payload.LongLength);
        uploadProgress.Total.ShouldBe(payload.LongLength);
        uploadProgress.Text.ShouldBe($"Uploading {name}");
        var row = items.Panel.ShouldNotBeNull().Views.OfType<TableView>().Single().Rows.ShouldHaveSingleItem();
        row[0].ShouldBe(name);
        row[1].ShouldBe(payload.Length.ToString(CultureInfo.InvariantCulture));
        row[2].ShouldBe(type);
        row[3].ShouldNotBeNullOrWhiteSpace();
        row[4].ShouldNotBeNullOrWhiteSpace();
        filtered.Panel.ShouldNotBeNull().Views.OfType<TableView>().Single().Rows.ShouldBeEmpty();
        var properties = metadata.Panel.ShouldNotBeNull().Views.OfType<PropertiesView>().Single().Items;
        properties.Single(item => item.Name == "ETag").Value.ShouldBe(row[4]);
        receiver.Direction.ShouldBe(FileTransferDirection.Download);
        receiver.SuggestedFileName.ShouldBe("sample.bin");
        downloaded.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Info);
        downloadProgress.ShouldNotBeNull().Completed.ShouldBe(payload.LongLength);
        downloadProgress.Total.ShouldBeNull();
        downloadProgress.Text.ShouldBe($"Downloading {name}");
        copy.AsSpan().SequenceEqual(payload).ShouldBeTrue();
        refused.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Error);
        preserved.ShouldBe("local edits");
        (await File.ReadAllBytesAsync(target, token)).AsSpan().SequenceEqual(payload).ShouldBeTrue();
        deleted.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Info);
        after.Panel.ShouldNotBeNull().Views.OfType<TableView>().Single().Rows.ShouldBeEmpty();
    }
}
