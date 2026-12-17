using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// A scan publishes the complete tree at once. Lookups can continue against the previous
// snapshot while a timer tick or Refresh reads files and checks process start times.
internal sealed class LocalDatabaseTree : IAsyncDisposable
{
    internal static readonly ToolNode Root = new("local", "Running locally", "local", true, "local",
        [new("database.local.refresh", "Refresh", "refresh", InvokesCommand: true)]);

    private readonly string? _directory;
    private readonly TimeSpan _interval;
    private readonly IReadOnlyList<QueryLanguage> _languages;
    private readonly Action<ToolNodeId> _changed;
    private readonly SemaphoreSlim _scan = new(1, 1);
    private volatile Snapshot _current = new();
    private PeriodicTimer? _timer;
    private Task _polling = Task.CompletedTask;
    private bool _disposed;

    internal LocalDatabaseTree(string? directory, TimeSpan interval, IReadOnlyList<QueryLanguage> languages,
        Action<ToolNodeId> changed)
    {
        _directory = directory;
        _interval = interval;
        _languages = languages;
        _changed = changed;
    }

    internal IReadOnlyList<ToolNode>? Children(ToolNodeId node) => _current.Children.GetValueOrDefault(node);

    internal DatabaseWorkspace? Find(string key) => _current.Workspaces.GetValueOrDefault(key);

    internal async ValueTask ScanAsync(bool startPolling, CancellationToken cancellationToken = default)
    {
        await _scan.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _directory is null || startPolling && _timer is not null)
            {
                return;
            }

            var programs = ReadPrograms(_directory, cancellationToken);
            if (startPolling)
            {
                _timer = new PeriodicTimer(_interval);
                _polling = PollAsync(_timer);
            }

            Snapshot previous = _current;
            if (previous.Matches(programs))
            {
                return;
            }

            var next = new Snapshot();
            foreach ((string id, LocalProgram snapshot) in programs)
            {
                try
                {
                    AddProgram(next, previous, id, snapshot);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // A program that cannot be built must not hide its neighbors. Retry it next scan.
                }
            }
            if (next.Programs.Count != programs.Count && previous.Matches(next.Programs))
            {
                return;
            }

            _current = next;
            try
            {
                // The first roots request loads the snapshot before the shell can expand this branch.
                if (!startPolling)
                {
                    _changed(Root.Id);
                }
            }
            finally
            {
                await Task.WhenAll(previous.Workspaces.Values.Except(next.Workspaces.Values)
                    .Select(item => item.DisposeAsync().AsTask())).ConfigureAwait(false);
            }
        }
        finally
        {
            _scan.Release();
        }
    }

    private async Task PollAsync(PeriodicTimer timer, CancellationToken cancellationToken = default)
    {
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await ScanAsync(startPolling: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A failed scan, notification or workspace teardown must not stop future ticks.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Snapshot previous;
        await _scan.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _timer?.Dispose();
            previous = _current;
            _current = new Snapshot();
        }
        finally
        {
            _scan.Release();
        }

        // A final tick might already be waiting for the scan gate.
        await Task.WhenAll(previous.Workspaces.Values.Select(item => item.DisposeAsync().AsTask()).Append(_polling))
            .ConfigureAwait(false);
    }

    private static Dictionary<string, LocalProgram> ReadPrograms(string directory, CancellationToken cancellationToken = default)
    {
        var programs = new Dictionary<string, LocalProgram>(StringComparer.Ordinal);
        string[] paths;
        try
        {
            paths = DevelopmentDirectory.EnumerateFolders(directory).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Retry on the next scan if the directory became inaccessible.
            return programs;
        }

        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!DevelopmentDirectory.TryReadFile(path, DatabaseDevelopmentFile.FileName, requireLive: true,
                    out var manifest, out var bytes) || !DatabaseDevelopmentFile.TryParse(bytes, out var file)
                    || file.Engines.Length == 0)
                {
                    continue;
                }

                // The binding includes the sanitized application and optional instance
                // sequence. The host suffix only distinguishes folders on disk.
                const string marker = ".database";
                string name = Path.GetFileName(path);
                int index = name.LastIndexOf(marker, StringComparison.Ordinal);
                string stem = Uri.EscapeDataString(index < 0 ? name : name.Remove(index, marker.Length));
                string id = FormattableString.Invariant($"local:{stem}:{manifest.ProcessStartTime.Ticks}");
                programs.TryAdd(id, new LocalProgram(manifest, file));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // A disappearing or inaccessible file must not hide other programs.
            }
        }

        return programs;
    }

    private void AddProgram(Snapshot next, Snapshot previous, string id, LocalProgram snapshot)
    {
        // Stage all nodes for this file before making any of them visible in the next snapshot.
        List<ToolNode> engines = [];
        var children = new Dictionary<ToolNodeId, List<ToolNode>> { [id] = engines };
        var workspaces = new Dictionary<string, DatabaseWorkspace>(StringComparer.Ordinal);
        foreach (DatabaseEngineEntry resource in snapshot.File.Engines)
        {
            DnsEndPoint? server = resource.Endpoints.Select(WireSession.ParseLocalEndPoint).FirstOrDefault(item => item is not null);
            string engineId = $"{id}:{Uri.EscapeDataString(resource.Name)}";
            if (server is null || children.ContainsKey(engineId))
            {
                continue;
            }

            DatabaseModel? model = resource.Model switch
            {
                "Sql" => DatabaseModel.Sql,
                "Document" => DatabaseModel.Documents,
                "Graph" => DatabaseModel.Graph,
                "KeyValuePair" => DatabaseModel.KeyValue,
                "Blob" => DatabaseModel.Blob,
                _ => null,
            };
            var engine = new ToolNode(engineId, resource.Name, DatabaseModelIcons.GetIcon(model), true, "engine", [], resource.Model);
            engines.Add(engine);
            List<ToolNode> databases = [];
            children[engineId] = databases;
            if (model is null || resource.Databases.Length == 0)
            {
                string label = model is null ? $"{resource.Model} engine (not supported)" : "No open databases";
                ToolNodeId message = $"{engineId}/message";
                databases.Add(new ToolNode(message, label, "info", false, "info", []));
                children[message] = [];
                continue;
            }

            foreach (string name in resource.Databases)
            {
                // Escaping both segments keeps '/' free for workspace descendants. Manual
                // connections always start with 'connection:', even if named like a local id.
                string key = $"{engineId}:{Uri.EscapeDataString(name)}";
                if (workspaces.ContainsKey(key))
                {
                    continue;
                }

                if (!previous.Workspaces.TryGetValue(key, out var workspace) || !workspace.Matches(model.Value, server))
                {
                    try
                    {
                        workspace = new DatabaseWorkspace(engine, key, new WireSession(server, model.Value, name),
                            _languages, _changed);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // A rejected session or workspace affects only this database.
                        continue;
                    }
                }

                workspaces.Add(key, workspace);
                databases.Add(workspace.Database);
            }
        }

        var program = new ToolNode(id, snapshot.Manifest.Application, "running", engines.Count != 0,
            "program", [], $"PID {snapshot.Manifest.ProcessId}");
        next.Programs.Add(id, snapshot);
        next.Children[Root.Id].Add(program);
        foreach (var entry in children)
        {
            next.Children.Add(entry.Key, entry.Value);
        }
        foreach (var entry in workspaces)
        {
            next.Workspaces.Add(entry.Key, entry.Value);
        }
    }

    private sealed record LocalProgram(DevelopmentManifest Manifest, DatabaseDevelopmentFile File)
    {
        internal bool HasSameContent(LocalProgram other)
            => Manifest.HasSameContent(other.Manifest) && File.HasSameContent(other.File);
    }

    private sealed class Snapshot
    {
        internal Dictionary<string, LocalProgram> Programs { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, DatabaseWorkspace> Workspaces { get; } = new(StringComparer.Ordinal);
        internal Dictionary<ToolNodeId, List<ToolNode>> Children { get; } = new() { [Root.Id] = [] };

        internal bool Matches(Dictionary<string, LocalProgram> programs)
            => Programs.Count == programs.Count && programs.All(item =>
                Programs.TryGetValue(item.Key, out var old) && old.HasSameContent(item.Value));
    }
}
