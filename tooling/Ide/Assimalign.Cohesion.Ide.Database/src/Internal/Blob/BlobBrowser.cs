using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob.Client;
using Assimalign.Cohesion.Database.Blob.Protocol;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed partial class BlobBrowser
{
    private const string defaultContentType = "application/octet-stream";
    private const int maxListFilters = 32;
    internal const string UploadFilesCommand = "database.blob.uploadFiles";

    private readonly OrderedDictionary<string, string> _listFilters = new(StringComparer.Ordinal);

    public static async ValueTask<ToolPanel> ListAsync(WireSession session, string container, string panelId,
        string prefix = "", CancellationToken cancellationToken = default)
    {
        BlobConnection connection = await session.ConnectAsync<BlobConnection>(cancellationToken).ConfigureAwait(false);
        var rows = new List<string[]>();
        int total = 0;
        await foreach (BlobProperties item in connection.GetBlobsAsync(container, prefix, cancellationToken).ConfigureAwait(false))
        {
            total++;
            if (total <= TableView.MaxRetainedRows)
            {
                rows.Add([item.Name, item.Length.ToString(CultureInfo.InvariantCulture), item.ContentType ?? "",
                    item.ModifiedAt.ToString("O", CultureInfo.InvariantCulture), item.ETag.ToString(CultureInfo.InvariantCulture)]);
            }
        }

        var name = new FormField("name", "Blob name", FormFieldKind.Text, true);
        return new ToolPanel(panelId, $"{container} blobs",
        [
            new FormView("list", "Browse blobs", [new("prefix", "Name prefix", FormFieldKind.Text, false, prefix)],
                "database.blob.list", "List"),
            new FormView("upload", Resources.UploadFilesTitle,
                [new("prefix", "Name prefix", FormFieldKind.Text, Hint: "images/"),
                    new("contentType", "Content type", FormFieldKind.Text)],
                UploadFilesCommand, "Choose files"),
            new TableView("blobs", [new("Name", "String"), new("Size", "Int64", TableColumnAlignment.Right),
                new("Content type", "String"), new("Modified", "DateTimeOffset"),
                new("ETag", "UInt64", TableColumnAlignment.Right)], rows, total),
            new FormView("properties", "Blob properties", [name], "database.blob.properties", "Inspect"),
            new FormView("download", "Download blob",
                [name, new("overwrite", "Replace existing file", FormFieldKind.Boolean, false, "false")],
                "database.blob.download", "Choose destination"),
            new FormView("delete", "Delete blob", [name], "database.blob.delete", "Delete"),
        ]);
    }

    public async ValueTask<ToolCommandResult> InvokeAsync(WireSession session, string container,
        ToolCommand command, CommandArguments fields, IProgress<ToolProgress>? progress, CancellationToken cancellationToken = default)
    {
        string action = command.CommandId.Value;
        if (action == "database.blob.list")
        {
            string prefix = fields.Text("prefix") ?? "";
            ToolPanel panel = await ListAsync(session, container, command.PanelId ?? Guid.NewGuid().ToString("N"),
                prefix, cancellationToken).ConfigureAwait(false);
            RememberListFilter(panel.Id, prefix);
            return new ToolCommandResult(Panel: panel);
        }

        if (action == UploadFilesCommand)
        {
            return await UploadBatchAsync(session, container, command, fields, progress, cancellationToken).ConfigureAwait(false);
        }

        string name = fields.Required("name");
        if (action is "database.blob.upload" or "database.blob.download")
        {
            bool upload = action == "database.blob.upload";
            string? path = fields.Text("path");
            if (path is null)
            {
                // Suggest only a basename. The shell supplies the actual local path on the callback.
                string file = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
                if (file is "" or "." or ".." || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    file = "blob";
                }

                var direction = upload ? FileTransferDirection.Upload : FileTransferDirection.Download;
                var transfer = new FileTransferView(direction, file, command.CommandId);
                return new ToolCommandResult(Panel: new ToolPanel(Guid.NewGuid().ToString("N"), name, [transfer]));
            }

            if (!Path.IsPathFullyQualified(path) || path.Contains('\0'))
            {
                throw CommandArguments.Invalid("path");
            }

            bool overwrite = fields.Flag("overwrite");
            BlobConnection client = await session.ConnectAsync<BlobConnection>(cancellationToken).ConfigureAwait(false);
            if (upload)
            {
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long length = input.Length;
                using var source = new BlobProgressStream(input, progress, length, $"Uploading {name}");
                long size = await client.UploadAsync(container, name, source, fields.Text("contentType") ?? defaultContentType,
                    length, overwrite, cancellationToken).ConfigureAwait(false);
                return new ToolCommandResult(Message: new(ToolMessageSeverity.Info, $"Uploaded {size} bytes."));
            }

            await DownloadAsync(client, container, name, path, overwrite, progress, cancellationToken).ConfigureAwait(false);
            return new ToolCommandResult(Message: new(ToolMessageSeverity.Info, "Download complete."));
        }

        BlobConnection connection = await session.ConnectAsync<BlobConnection>(cancellationToken).ConfigureAwait(false);
        switch (action)
        {
            case "database.blob.properties":
                BlobProperties? properties = await connection.GetPropertiesAsync(container, name, cancellationToken).ConfigureAwait(false);
                if (properties is not { } item)
                {
                    return new ToolCommandResult(Message: new(ToolMessageSeverity.Warning, "Blob not found."));
                }

                var view = new PropertiesView([
                    new("Name", item.Name), new("Size", item.Length.ToString(CultureInfo.InvariantCulture)),
                    new("Content type", item.ContentType ?? ""), new("ETag", item.ETag.ToString(CultureInfo.InvariantCulture)),
                    new("Checksum", $"0x{item.Checksum:X8}"), new("Created", item.CreatedAt.ToString("O", CultureInfo.InvariantCulture)),
                    new("Modified", item.ModifiedAt.ToString("O", CultureInfo.InvariantCulture)),
                ]);
                return new ToolCommandResult(Panel: new ToolPanel(Guid.NewGuid().ToString("N"), "Blob properties", [view]));
            case "database.blob.delete":
                bool deleted = await connection.DeleteAsync(container, name, cancellationToken).ConfigureAwait(false);
                return new ToolCommandResult(Message: deleted
                    ? new(ToolMessageSeverity.Info, "Blob deleted.") : new(ToolMessageSeverity.Warning, "Blob not found."));
            default:
                throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
        }
    }

    private void RememberListFilter(string panelId, string prefix)
    {
        // Only filtered lists need state. Bound it like the host's retained table panels.
        _listFilters.Remove(panelId);
        if (prefix.Length != 0)
        {
            if (_listFilters.Count == maxListFilters)
            {
                _listFilters.RemoveAt(0);
            }
            _listFilters.Add(panelId, prefix);
        }
    }

    private static async ValueTask DownloadAsync(BlobConnection connection, string container, string name, string path,
        bool overwrite, IProgress<ToolProgress>? progress, CancellationToken cancellationToken = default)
    {
        // A cancelled or incomplete exchange must leave even an opted-in replacement intact.
        // Stage beside the target and let the final move enforce the requested overwrite policy.
        string temporary = Path.Combine(Path.GetDirectoryName(path) ?? throw CommandArguments.Invalid("path"),
            Path.GetRandomFileName());
        var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        bool moved = false;
        try
        {
            await using (destination.ConfigureAwait(false))
            {
                await using Stream input = await connection.DownloadAsync(container, name, cancellationToken).ConfigureAwait(false);
                using var source = new BlobProgressStream(input, progress, GetLength(input), $"Downloading {name}");
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                File.Delete(temporary);
            }
        }
    }

    private static long? GetLength(Stream input)
    {
        try
        {
            return input.Length;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }
}
