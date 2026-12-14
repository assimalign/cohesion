using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.RpcContracts.Documents;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

// Document events arrive independently of the Remote UI synchronization context.
internal sealed class DocumentTargets : IDocumentEventsListener
{
    private const string activeFile = ".active";
    private readonly Dictionary<string, QueryTarget> _targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileInfo> _files = [];
    private readonly string _session;
    private IDisposable? _active;

    internal DocumentTargets(string? root = null)
    {
        var queries = new DirectoryInfo(root ?? Path.Combine(Path.GetTempPath(), "Cohesion", "Queries"));
        _session = Path.Combine(queries.FullName, Guid.NewGuid().ToString("N"));
        if (queries.Exists)
        {
            TryCleanup(() =>
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (var folder in queries.EnumerateDirectories())
                {
                    // Limit cleanup to our session folders. A long-running VS instance may still own one.
                    if (Guid.TryParseExact(folder.Name, "N", out _) && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint)
                        && folder.LastWriteTimeUtc < cutoff && !File.Exists(Path.Combine(folder.FullName, activeFile)))
                    {
                        TryCleanup(() => folder.Delete(recursive: true));
                    }
                }
            });
        }
    }

    // Queue the notification in the same order as the map mutation, including rename pairs.
    internal event Action<RpcRequest>? Changed;

    private void Bind(Uri document, QueryTarget target)
    {
        _targets[document.LocalPath] = target;
        var binding = new DocumentBind(document.AbsoluteUri, target.ToolId, target.Language, target.Node);
        Changed?.Invoke(new RpcRequest("2.0", "cohesion/document/bind",
            Params: JsonSerializer.SerializeToElement(binding, IdeJsonContext.Default.DocumentBind)));
    }

    private void Unbind(Uri document)
    {
        Changed?.Invoke(new RpcRequest("2.0", "cohesion/document/unbind",
            Params: JsonSerializer.SerializeToElement(new DocumentUnbind(document.AbsoluteUri), IdeJsonContext.Default.DocumentUnbind)));
    }

    internal string NewPath(string language, string? label)
    {
        // Keep the display label separate from the opaque target id and constrain it to one path component.
        string name = string.IsNullOrWhiteSpace(label) ? "Query" : new string(label.Trim().Take(80)
            .Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '_').ToArray());
        lock (_targets)
        {
            if (_active is null)
            {
                Directory.CreateDirectory(_session);
                _active = File.OpenHandle(Path.Combine(_session, activeFile), FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, FileOptions.DeleteOnClose);
            }
            var file = new FileInfo(Path.Combine(_session, $"{name} {_files.Count + 1}{QueryDocumentTypes.Extension(language)}"));
            _files.Add(file);
            return file.FullName;
        }
    }

    internal void Remember(Uri document, string toolId, OpenDocumentView instruction)
    {
        lock (_targets)
        {
            Bind(document, new QueryTarget(toolId, instruction.Language, instruction.TargetNodeId));
        }
    }

    internal QueryTarget? Find(Uri document)
    {
        lock (_targets)
        {
            return document.IsFile ? _targets.GetValueOrDefault(document.LocalPath) : null;
        }
    }

    internal Uri? FindDocument(QueryTarget target)
    {
        lock (_targets)
        {
            // Two open queries can have identical routing information. Only the original
            // instance follows a rename, and it disappears when that document closes.
            string? path = _targets.FirstOrDefault(item => ReferenceEquals(item.Value, target)).Key;
            return path is null ? null : new Uri(path);
        }
    }

    internal void Clear()
    {
        lock (_targets)
        {
            foreach (string path in _targets.Keys)
            {
                Unbind(new Uri(path));
            }
            _targets.Clear();
        }
    }

    public Task ClosedAsync(DocumentEventArgs e, CancellationToken cancellationToken = default)
    {
        lock (_targets)
        {
            if (e.Moniker.IsFile && _targets.Remove(e.Moniker.LocalPath))
            {
                Unbind(e.Moniker);
            }
        }
        return Task.CompletedTask;
    }

    public Task RenamedAsync(RenamedDocumentEventArgs e, CancellationToken cancellationToken = default)
    {
        lock (_targets)
        {
            if (e.OldMoniker.IsFile && _targets.Remove(e.OldMoniker.LocalPath, out var target))
            {
                Unbind(e.OldMoniker);
                if (e.Moniker.IsFile)
                {
                    Bind(e.Moniker, target);
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task OpenedAsync(DocumentEventArgs e, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task SavingAsync(DocumentEventArgs e, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task SavedAsync(DocumentEventArgs e, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ShownAsync(DocumentEventArgs e, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task HiddenAsync(DocumentEventArgs e, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Dispose()
    {
        lock (_targets)
        {
            Clear();
            if (_active is null)
            {
                return;
            }
            foreach (var file in _files)
            {
                TryCleanup(() =>
                {
                    if (file.Exists && file.Length == 0)
                    {
                        file.Delete();
                    }
                });
            }
            _active.Dispose();
            _active = null;
            TryCleanup(() => Directory.Delete(_session, recursive: false));
        }
    }

    private static void TryCleanup(Action cleanup)
    {
        try
        {
            cleanup();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A non-empty or locked session can be revisited at a later startup.
        }
    }
}

internal sealed record QueryTarget(string ToolId, string Language, ToolNodeId Node)
{
    internal QueryRequest CreateRequest(string text, int start, int end)
        => start == end ? new(Language, text, Node) : new(Language, text, Node, start, end);
}
