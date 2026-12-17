using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Ide.Web.Internal;

internal sealed class LocalWebTree : IAsyncDisposable
{
    internal static readonly ToolNode Root = new("local", "Running locally", "local", true, "local",
        [new("web.local.refresh", "Refresh", "refresh", InvokesCommand: true)], ReloadOnExpand: true);

    private readonly string? _directory;
    private readonly TimeSpan _interval;
    private readonly Lock _gate = new();
    private readonly Channel<ToolNodeId?> _changes = Channel.CreateUnbounded<ToolNodeId?>();
    private volatile Dictionary<string, WebProgram> _programs = new(StringComparer.Ordinal);
    private PeriodicTimer? _timer;
    private Task _polling = Task.CompletedTask;
    private bool _disposed;

    internal LocalWebTree(string? directory, TimeSpan interval)
    {
        _directory = directory;
        _interval = interval;
    }

    internal IAsyncEnumerable<ToolNodeId?> WatchChangesAsync(CancellationToken cancellationToken = default)
        => _changes.Reader.ReadAllAsync(cancellationToken);

    internal WebProgram? Find(ToolNodeId id)
    {
        if (id == default) { return null; }
        int slash = id.Value.IndexOf('/');
        return _programs.GetValueOrDefault(slash < 0 ? id.Value : id.Value[..slash]);
    }

    internal IReadOnlyList<ToolNode> Expand(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Scan(notify: _timer is not null, cancellationToken);
            if (_timer is null && _directory is not null)
            {
                _timer = new PeriodicTimer(_interval);
                _polling = PollAsync(_timer);
            }
            return [.. _programs.Values.Select(app => app.Node)];
        }
    }

    private async Task PollAsync(PeriodicTimer timer, CancellationToken cancellationToken = default)
    {
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            Scan(notify: true, cancellationToken);
        }
    }

    internal void Scan(bool notify, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_disposed || _directory is null) { return; }
            var files = new List<(string Path, ConnectionFile File)>();
            try
            {
                var folder = new DirectoryInfo(_directory);
                if (folder.Exists && folder.LinkTarget is null)
                {
                    foreach (string path in Directory.GetFiles(_directory, "*.json"))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (ReadProgram(path) is { } file) { files.Add((path, file)); }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // An inaccessible directory can become readable on the next tick.
                return;
            }

            var next = new Dictionary<string, WebProgram>(StringComparer.Ordinal);
            foreach (var (id, file) in AssignIds(files))
            {
                next[id] = _programs.TryGetValue(id, out var previous) && previous.File.HasSameContent(file)
                    ? previous : new WebProgram(id, file, (WebResource)file.Resources[0]);
            }
            if (_programs.Count == next.Count && next.All(pair => _programs.GetValueOrDefault(pair.Key) == pair.Value))
            {
                return;
            }
            _programs = next;
            if (notify) { _changes.Writer.TryWrite(Root.Id); }
        }
    }

    private static ConnectionFile? ReadProgram(string path)
    {
        try
        {
            if (!ConnectionFile.TryRead(path, out var file, requirePrivateWrite: true, resourceKind: "web")
                || file.Resources is not [WebResource])
            {
                return null;
            }
            if (ConnectionFile.IsLive(file.ProcessId, file.ProcessStartTime)) { return file; }
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Losing one file must not hide the other running programs.
        }
        return null;
    }

    // The publisher truncates and sanitizes the file name. Only its sequence belongs
    // in the binding. Use the complete application name from the validated contents.
    internal static IEnumerable<(string Id, ConnectionFile File)> AssignIds(IEnumerable<(string Path, ConnectionFile File)> files)
    {
        const string marker = ".web.";
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (path, file) in files.OrderBy(item => item.File.ProcessStartTime)
            .ThenBy(item => item.File.ProcessId).ThenBy(item => item.Path, StringComparer.Ordinal))
        {
            string id = $"web:{Uri.EscapeDataString(file.Application)}";
            string stem = Path.GetFileNameWithoutExtension(path);
            int index = stem.LastIndexOf(marker, StringComparison.Ordinal);
            if (index >= 0 && long.TryParse(stem.AsSpan(index + marker.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out long sequence) && sequence > 0)
            {
                // A colon cannot occur in the escaped name, even for an app called Orders.2.
                id = FormattableString.Invariant($"{id}:{sequence}");
            }
            int instance = counts.GetValueOrDefault(id) + 1;
            counts[id] = instance;
            yield return (instance == 1 ? id : FormattableString.Invariant($"{id}:instance:{instance}"), file);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _changes.Writer.TryComplete();
            _programs = new(StringComparer.Ordinal);
            return new(_polling);
        }
    }
}
