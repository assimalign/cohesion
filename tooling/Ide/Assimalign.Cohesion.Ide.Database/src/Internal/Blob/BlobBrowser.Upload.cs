using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob.Client;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed partial class BlobBrowser
{
    private const int maxUploadFiles = 1000;
    private const int maxConflictNames = 5;

    private static readonly Dictionary<string, string> _contentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".html"] = "text/html", [".htm"] = "text/html",
        [".css"] = "text/css",
        [".js"] = "text/javascript", [".mjs"] = "text/javascript",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".csv"] = "text/csv",
        [".md"] = "text/markdown",
        [".yaml"] = "application/yaml", [".yml"] = "application/yaml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml",
        [".webp"] = "image/webp",
        [".ico"] = "image/vnd.microsoft.icon",
        [".bmp"] = "image/bmp",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",
        [".7z"] = "application/x-7z-compressed",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".wasm"] = "application/wasm",
    };

    private async ValueTask<ToolCommandResult> UploadBatchAsync(WireSession session, string container,
        ToolCommand command, CommandArguments fields, IProgress<ToolProgress>? progress, CancellationToken cancellationToken = default)
    {
        if (fields.Array("paths") is not { } paths)
        {
            return UploadInstruction(new FileTransferView(FileTransferDirection.Upload, "", command.CommandId, Multiple: true));
        }

        string? conflict = fields.Text("conflict");
        if (conflict is not (null or "replace" or "skip"))
        {
            throw CommandArguments.Invalid("conflict");
        }

        string prefix = fields.Text("prefix") ?? "";
        if (prefix.Length > 0 && !prefix.EndsWith('/'))
        {
            prefix += "/";
        }
        string? contentType = fields.Text("contentType");
        UploadFile[] files = ReadUploadFiles(paths, prefix, out long total);
        var existing = new HashSet<string>(StringComparer.Ordinal);
        string currentName = files[0].Name;
        int uploaded = 0;
        int skipped = 0;
        long uploadedBytes = 0;
        long completed = 0;
        ToolMessage message;
        try
        {
            BlobConnection connection = await session.ConnectAsync<BlobConnection>(cancellationToken).ConfigureAwait(false);
            foreach (UploadFile file in files)
            {
                currentName = file.Name;
                if (await connection.GetPropertiesAsync(container, file.Name, cancellationToken).ConfigureAwait(false) is not null)
                {
                    existing.Add(file.Name);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (conflict is null && existing.Count != 0)
            {
                string names = string.Join(", ", files.Where(file => existing.Contains(file.Name))
                    .Take(maxConflictNames).Select(file => file.Name));
                if (existing.Count > maxConflictNames)
                {
                    names = string.Format(CultureInfo.CurrentCulture, Resources.UploadMoreConflicts,
                        names, existing.Count - maxConflictNames);
                }
                var question = new ChoiceView(
                    string.Format(CultureInfo.CurrentCulture, Resources.UploadConflicts, existing.Count, files.Length, container, names),
                    "conflict", [new("skip", Resources.UploadSkipExisting), new("replace", Resources.UploadReplaceAll)], command.CommandId);
                return UploadInstruction(question);
            }

            for (int index = 0; index < files.Length; index++)
            {
                UploadFile file = files[index];
                currentName = file.Name;
                cancellationToken.ThrowIfCancellationRequested();
                if (conflict == "skip" && existing.Contains(file.Name))
                {
                    skipped++;
                    completed += file.Length;
                    progress?.Report(new ToolProgress(completed, total, string.Format(CultureInfo.CurrentCulture,
                        Resources.UploadSkippedProgress, index + 1, files.Length, file.Name)));
                    continue;
                }

                string text = string.Format(CultureInfo.CurrentCulture, Resources.UploadProgress, index + 1, files.Length, file.Name);
                await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (input.Length != file.Length)
                {
                    throw new IOException(ErrorMessages.UploadFileChanged);
                }
                using var source = new BlobProgressStream(input, progress, file.Length, text, completed, total);
                string type = string.IsNullOrWhiteSpace(contentType)
                    ? _contentTypes.GetValueOrDefault(Path.GetExtension(file.Path), defaultContentType)
                    : contentType;
                uploadedBytes += await connection.UploadAsync(container, file.Name, source, type, file.Length,
                    overwrite: conflict == "replace", cancellationToken).ConfigureAwait(false);
                completed += file.Length;
                uploaded++;
            }

            string summary = string.Format(CultureInfo.CurrentCulture,
                uploaded == 1 ? Resources.UploadCompletedSingle : Resources.UploadCompleted, uploaded, FormatBytes(uploadedBytes));
            if (skipped > 0)
            {
                summary += " " + string.Format(CultureInfo.CurrentCulture, Resources.UploadSkippedSummary, skipped);
            }
            message = new(ToolMessageSeverity.Info, summary);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            message = new(ToolMessageSeverity.Warning, string.Format(CultureInfo.CurrentCulture,
                Resources.UploadCancelled, uploaded, files.Length));
        }
        catch (Exception exception) when (IsUploadFailure(exception))
        {
            message = new(ToolMessageSeverity.Error, string.Format(CultureInfo.CurrentCulture, Resources.UploadStopped,
                currentName, WireSession.Describe(exception).TrimEnd('.'), uploaded, files.Length));
        }

        return await RefreshAfterUploadAsync(session, container, command.PanelId, message, cancellationToken).ConfigureAwait(false);
    }

    private static ToolCommandResult UploadInstruction(ToolView view)
        => new(Panel: new ToolPanel(Guid.NewGuid().ToString("N"), Resources.UploadFilesTitle, [view]));

    private static UploadFile[] ReadUploadFiles(JsonElement paths, string prefix, out long total)
    {
        int count = paths.GetArrayLength();
        if (count == 0)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.UploadFilesRequired);
        }
        if (count > maxUploadFiles)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.UploadFileLimit, maxUploadFiles));
        }

        var files = new UploadFile[count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        total = 0;
        int index = 0;
        foreach (JsonElement item in paths.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } path
                || path.Contains('\0') || !Path.IsPathFullyQualified(path))
            {
                throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.UploadPathInvalid);
            }
            if (Directory.Exists(path))
            {
                throw ToolException.Create(ToolErrorCode.InvalidParams,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.UploadFolder, new DirectoryInfo(path).Name));
            }
            var file = new FileInfo(path);
            // FileInfo reports the link's length on Unix. The blob keeps the selected
            // basename and uses the target file's length for validation and progress.
            FileInfo? contents;
            try
            {
                contents = file.LinkTarget is null ? file : file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo;
            }
            catch (IOException)
            {
                contents = null;
            }
            if (contents is not { Exists: true })
            {
                throw ToolException.Create(ToolErrorCode.InvalidParams,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.UploadFileMissing, path));
            }
            string name = prefix + file.Name;
            if (!names.Add(name))
            {
                throw ToolException.Create(ToolErrorCode.InvalidParams,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.UploadNameDuplicate, name));
            }
            long length = contents.Length;
            if (length > long.MaxValue - total)
            {
                throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.UploadSizeOverflow);
            }
            total += length;
            files[index++] = new UploadFile(path, name, length);
        }
        return files;
    }

    private async ValueTask<ToolCommandResult> RefreshAfterUploadAsync(WireSession session, string container,
        string? panelId, ToolMessage message, CancellationToken cancellationToken = default)
    {
        if (panelId is null)
        {
            return new ToolCommandResult(Message: message);
        }
        string prefix = _listFilters.GetValueOrDefault(panelId, "");
        try
        {
            ToolPanel panel;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                panel = await ListAsync(session, container, panelId, prefix, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancellation can retire the wire connection. Reconnect for the read and bound
                // its lifetime separately so the cancelled request can still return the new rows.
                using var refresh = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                panel = await ListAsync(session, container, panelId, prefix, refresh.Token).ConfigureAwait(false);
            }
            RememberListFilter(panelId, prefix);
            return new ToolCommandResult(Panel: panel, Message: message);
        }
        catch (Exception exception) when (IsUploadFailure(exception) || exception is OperationCanceledException)
        {
            var severity = message.Severity == ToolMessageSeverity.Error ? ToolMessageSeverity.Error : ToolMessageSeverity.Warning;
            return new ToolCommandResult(Message: new(severity, string.Format(CultureInfo.CurrentCulture,
                Resources.UploadListRefreshFailed, message.Text, WireSession.Describe(exception))));
        }
    }

    private static bool IsUploadFailure(Exception exception)
        => WireSession.IsFailure(exception) || exception is IOException or UnauthorizedAccessException or ArgumentException;

    private static string FormatBytes(long bytes)
    {
        ReadOnlySpan<string> units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
        decimal size = bytes;
        int unit = 0;
        while (size >= 1000)
        {
            size /= 1000;
            unit++;
        }
        return $"{size:0.#} {units[unit]}";
    }

    private sealed record UploadFile(string Path, string Name, long Length);
}
