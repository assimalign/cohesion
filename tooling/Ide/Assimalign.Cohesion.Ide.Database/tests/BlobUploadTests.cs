using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Protocol;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Checks batch commands and their results against a live Blob database.
/// </summary>
public sealed class BlobUploadTests
{
    /// <summary>
    /// Exercises the two upload entry points, content types, progress and list refresh.
    /// </summary>
    /// <returns>The batch upload check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Upload files: Should name files, infer types and refresh the filtered panel")]
    public async Task Invoke_TreeAndListUploads_ShouldNameFilesAndKeepPanelAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        await using var engine = await CreateEngineAsync(program, token);
        await using var ide = new DatabaseIde(token);
        var container = await OpenContainerAsync(ide, program, engine, token);
        var action = container.Actions.Single(action => action.Title == "Upload files...");
        var files = new[] { "notes.TXT", "photo.jpeg", "raw.custom" };
        var paths = new[] { WriteFile(program, files[0], "123"), WriteFile(program, files[1], "123"), Path.Combine(program.RootPath, files[2]) };
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(paths[2], "123");
        }
        else
        {
            File.CreateSymbolicLink(paths[2], paths[0]);
        }
        var args = UploadArguments(paths);

        var treePicker = await ide.InvokeAsync(container, action.Id, cancellationToken: token);
        var uploaded = await ide.InvokeAsync(container, action.Id, args, cancellationToken: token);
        var progress = ide.LastProgress.ShouldNotBeNull();
        var list = await ide.OpenAsync(container, "Browse blobs", token);
        var filtered = await ide.InvokeAsync(container, "database.blob.list", new JsonObject { ["prefix"] = "images/" }, list.Id, token);
        var form = filtered.Panel.ShouldNotBeNull().Views.OfType<FormView>().Single(view => view.Title == "Upload files");
        var listPicker = await ide.InvokeAsync(container, form.CommandId,
            new JsonObject { ["prefix"] = "images", ["contentType"] = "application/test" }, list.Id, token);
        args["prefix"] = "images";
        args["contentType"] = "application/test";
        var refreshed = await ide.InvokeAsync(container, form.CommandId, args, list.Id, token);

        action.InvokesCommand.ShouldBeTrue();
        action.AcceptsFiles.ShouldBeTrue();
        treePicker.Panel.ShouldNotBeNull().Views.ShouldHaveSingleItem().ShouldBeOfType<FileTransferView>().Multiple.ShouldBeTrue();
        listPicker.Panel.ShouldNotBeNull().Views.ShouldHaveSingleItem().ShouldBeOfType<FileTransferView>().Multiple.ShouldBeTrue();
        form.SubmitLabel.ShouldBe("Choose files");
        form.Fields[0].Hint.ShouldBe("images/");
        uploaded.Panel.ShouldBeNull();
        uploaded.Message.ShouldNotBeNull().Text.ShouldBe("Uploaded 3 blobs (9 B).");
        progress.Completed.ShouldBe(9);
        progress.Total.ShouldBe(9);
        progress.Text.ShouldBe("Uploading 3 of 3: raw.custom");
        Rows(list).Select(row => row[0]).ShouldBe(files);
        Rows(list).Select(row => row[2]).ShouldBe(["text/plain", "image/jpeg", "application/octet-stream"]);
        refreshed.Panel.ShouldNotBeNull().Id.ShouldBe(list.Id);
        Rows(refreshed.Panel).Select(row => row[0]).ShouldBe(files.Select(name => "images/" + name));
        Rows(refreshed.Panel).All(row => row[2] == "application/test").ShouldBeTrue();
    }

    /// <summary>
    /// Checks the conflict preview and both decisions against existing and new files.
    /// </summary>
    /// <returns>The conflict handling check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Upload conflicts: Should ask before writes and apply skip or replace")]
    public async Task Invoke_Conflicts_ShouldPreviewNamesAndApplyDecisionAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        await using var engine = await CreateEngineAsync(program, token);
        await using var ide = new DatabaseIde(token);
        var container = await OpenContainerAsync(ide, program, engine, token);
        var names = Enumerable.Range(1, 7).Select(i => $"file{i}.txt").ToArray();
        var paths = names.Select(name => WriteFile(program, name, "old")).ToArray();
        await ide.InvokeAsync(container, "database.blob.uploadFiles", UploadArguments(paths[..6]), cancellationToken: token);
        foreach (string path in paths)
        {
            await File.WriteAllTextAsync(path, "replacement", token);
        }
        var args = UploadArguments(paths);

        var result = await ide.InvokeAsync(container, "database.blob.uploadFiles", args, cancellationToken: token);
        var question = result.Panel.ShouldNotBeNull().Views.ShouldHaveSingleItem().ShouldBeOfType<ChoiceView>();
        var unchanged = await ide.OpenAsync(container, "Browse blobs", token);
        args[question.Field] = "skip";
        var skipped = await ide.InvokeAsync(container, question.CommandId, args, unchanged.Id, token);
        args[question.Field] = "replace";
        var replaced = await ide.InvokeAsync(container, question.CommandId, args, unchanged.Id, token);

        question.Message.ShouldBe("6 of 7 blobs already exist in images: file1.txt, file2.txt, file3.txt, file4.txt, file5.txt and 1 more");
        question.Field.ShouldBe("conflict");
        question.Choices.ShouldBe([new("skip", "Skip existing"), new("replace", "Replace all")]);
        Rows(unchanged).Select(row => row[0]).ShouldBe(names[..6]);
        Rows(unchanged).All(row => row[1] == "3").ShouldBeTrue();
        skipped.Message.ShouldNotBeNull().Text.ShouldBe("Uploaded 1 blob (11 B). Skipped 6 that already exist.");
        var afterSkip = Rows(skipped.Panel.ShouldNotBeNull());
        afterSkip.Select(row => row[0]).ShouldBe(names);
        afterSkip.Select(row => row[1]).ShouldBe(["3", "3", "3", "3", "3", "3", "11"]);
        replaced.Message.ShouldNotBeNull().Text.ShouldBe("Uploaded 7 blobs (77 B).");
        Rows(replaced.Panel.ShouldNotBeNull()).All(row => row[1] == "11").ShouldBeTrue();
    }

    /// <summary>
    /// Checks that a bad path, duplicate name or oversized selection prevents all writes.
    /// </summary>
    /// <returns>The rejected batch check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Upload validation: Should reject the entire selection before writing")]
    public async Task Invoke_InvalidBatch_ShouldRejectBeforeAnyUploadAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        await using var engine = await CreateEngineAsync(program, token);
        await using var ide = new DatabaseIde(token);
        var container = await OpenContainerAsync(ide, program, engine, token);
        var folder = Directory.CreateDirectory(Path.Combine(program.RootPath, "other-files"));
        string valid = WriteFile(program, "same.txt", "one");
        string duplicate = Path.Combine(folder.FullName, "same.txt");
        await File.WriteAllTextAsync(duplicate, "two", token);
        List<(string[] Paths, string Message)> invalid =
        [
            ([valid, duplicate], "same.txt"),
            ([valid, folder.FullName], "folder 'other-files'"),
            ([valid, "relative.txt"], "fully qualified"),
            ([valid, valid + "\0"], "NUL"),
            ([valid, Path.Combine(folder.FullName, "missing.txt")], "does not identify an existing file"),
            (Enumerable.Repeat(valid, 1001).ToArray(), "files per upload"),
        ];
        if (!OperatingSystem.IsWindows())
        {
            string brokenLink = Path.Combine(program.RootPath, "broken.txt");
            File.CreateSymbolicLink(brokenLink, Path.Combine(program.RootPath, "missing.txt"));
            invalid.Add(([valid, brokenLink], "does not identify an existing file"));
        }

        foreach (var (paths, message) in invalid)
        {
            var command = new ToolCommand(ide.Tool.Descriptor.Id, "database.blob.uploadFiles",
                JsonElement.Parse(UploadArguments(paths).ToJsonString()), container.Id);
            var error = await Should.ThrowAsync<ToolException>(() => ide.Tool.InvokeAsync(command, cancellationToken: token).AsTask());
            error.Code.ShouldBe(ToolErrorCode.InvalidParams);
            error.Message.ShouldContain(message);
        }
        Rows(await ide.OpenAsync(container, "Browse blobs", token)).ShouldBeEmpty();
    }

    /// <summary>
    /// Cancels after an acknowledged chunk of the second file and checks the committed rows.
    /// </summary>
    /// <returns>The batch cancellation check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Upload cancel: Should retain completed files and refresh without a partial blob")]
    public async Task Invoke_CancelMidBatch_ShouldKeepOnlyCommittedFilesAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        await using var engine = await CreateEngineAsync(program, token);
        await using var ide = new DatabaseIde(token);
        var container = await OpenContainerAsync(ide, program, engine, token);
        var list = await ide.OpenAsync(container, "Browse blobs", token);
        string first = WriteFile(program, "first.txt", "ok");
        string second = Path.Combine(program.RootPath, "second.bin");
        await File.WriteAllBytesAsync(second, new byte[4 * BlobProtocol.MaxChunkLength], token);
        string third = WriteFile(program, "third.txt", "later");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var progress = new CallbackProgress(update =>
        {
            if (update.Text == "Uploading 2 of 3: second.bin" && update.Completed > 2)
            {
                cancellation.Cancel();
            }
        });
        var command = new ToolCommand(ide.Tool.Descriptor.Id, "database.blob.uploadFiles",
            JsonElement.Parse(UploadArguments(first, second, third).ToJsonString()), container.Id, list.Id);

        var result = await ide.Tool.InvokeAsync(command, progress, cancellation.Token);
        var server = await ide.OpenAsync(container, "Browse blobs", token);

        cancellation.IsCancellationRequested.ShouldBeTrue();
        result.Message.ShouldBe(new ToolMessage(ToolMessageSeverity.Warning, "Cancelled after 1 of 3 blobs."));
        result.Panel.ShouldNotBeNull().Id.ShouldBe(list.Id);
        Rows(result.Panel).ShouldHaveSingleItem()[0].ShouldBe("first.txt");
        Rows(server).ShouldHaveSingleItem()[0].ShouldBe("first.txt");
    }

    /// <summary>
    /// Changes a file after validation to exercise failure handling during the batch.
    /// </summary>
    /// <returns>The failed upload and refresh check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Upload failure: Should stop at the first error and refresh the list")]
    public async Task Invoke_FileChangesDuringBatch_ShouldStopAndRefreshAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        await using var engine = await CreateEngineAsync(program, token);
        await using var ide = new DatabaseIde(token);
        var container = await OpenContainerAsync(ide, program, engine, token);
        var list = await ide.OpenAsync(container, "Browse blobs", token);
        string first = WriteFile(program, "first.txt", "ok");
        string second = WriteFile(program, "second.txt", "before");
        string third = WriteFile(program, "third.txt", "later");
        var progress = new CallbackProgress(update =>
        {
            if (update.Text == "Uploading 1 of 3: first.txt" && update.Completed == 2)
            {
                File.AppendAllText(second, "changed");
            }
        });
        var command = new ToolCommand(ide.Tool.Descriptor.Id, "database.blob.uploadFiles",
            JsonElement.Parse(UploadArguments(first, second, third).ToJsonString()), container.Id, list.Id);

        var result = await ide.Tool.InvokeAsync(command, progress, token);

        result.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Error);
        result.Message.Text.ShouldBe("Stopped at second.txt: The file size changed after the batch was checked. 1 of 3 uploaded.");
        result.Panel.ShouldNotBeNull().Id.ShouldBe(list.Id);
        Rows(result.Panel).ShouldHaveSingleItem()[0].ShouldBe("first.txt");
    }

    private static ValueTask<BlobDatabaseEngine> CreateEngineAsync(DatabaseProgram program, CancellationToken cancellationToken = default)
    {
        var builder = BlobDatabaseEngine.CreateBuilder("ide-upload");
        builder.Options.RootPath = program.RootPath;
        return builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(cancellationToken);
    }

    private static async Task<ToolNode> OpenContainerAsync(DatabaseIde ide, DatabaseProgram program, BlobDatabaseEngine engine,
        CancellationToken cancellationToken = default)
    {
        var store = await engine.OpenDatabaseAsync("smoke", cancellationToken);
        await using (var session = await store.CreateSessionAsync(cancellationToken))
        {
            await session.CreateContainerAsync("images", cancellationToken);
        }
        var database = await ide.ConnectAsync("Blob", await program.StartAsync(engine, cancellationToken), cancellationToken);
        await ide.InvokeAsync(database, "database.container.open", new JsonObject { ["name"] = "images" },
            cancellationToken: cancellationToken);
        return (await ide.ChildrenAsync(database, cancellationToken)).Single(node => node.Context == "container");
    }

    private static string WriteFile(DatabaseProgram program, string name, string contents)
    {
        string path = Path.Combine(program.RootPath, name);
        File.WriteAllText(path, contents);
        return path;
    }

    private static JsonObject UploadArguments(params string[] paths)
        => new() { ["paths"] = new JsonArray(paths.Select(path => (JsonNode?)JsonValue.Create(path)).ToArray()) };

    private static IReadOnlyList<string[]> Rows(ToolPanel panel)
        => panel.Views.OfType<TableView>().Single().Rows;

    private sealed class CallbackProgress : IProgress<ToolProgress>
    {
        private readonly Action<ToolProgress> _report;

        internal CallbackProgress(Action<ToolProgress> report) => _report = report;

        public void Report(ToolProgress value) => _report(value);
    }
}
