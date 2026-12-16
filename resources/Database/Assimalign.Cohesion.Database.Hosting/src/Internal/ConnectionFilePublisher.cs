using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;

namespace Assimalign.Cohesion.Database.Hosting.Internal;

[DebuggerDisplay("ConnectionFilePublisher")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class ConnectionFilePublisher
{
    private const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;

    // Applications hosted in one process share both the PID and the entry assembly.
    private static long _lastSequence = -1;
    private readonly string _application = Assembly.GetEntryAssembly()?.GetName().Name ?? "database";
    private readonly string _directory;
    private readonly Lock _gate = new();
    private FileInfo? _published;
    private bool _stopping;

    internal ConnectionFilePublisher(string directory)
    {
        _directory = directory;
        FileName = ConnectionFile.GetFileName(Environment.ProcessId, _application, Interlocked.Increment(ref _lastSequence));
    }

    internal string FileName { get; }

    internal void Publish(DatabaseApplicationContext context)
    {
        try
        {
            var resources = new List<ConnectionResource>();
            foreach (DatabaseEngine engine in context.Engines)
            {
                string[] endpoints = [.. engine.Servers.Select(server => server.EndPoint).OfType<IPEndPoint>().Select(FormatEndpoint)];
                if (endpoints.Length > 0)
                {
                    // The version 1 connection file schema names this model KeyValueStore.
                    string model = engine.Model == EngineModel.KeyValuePair ? "KeyValueStore" : engine.Model.ToString();
                    resources.Add(new ConnectionResource("database", engine.Name, model, endpoints,
                        [.. engine.OpenDatabases.Select(database => database.Name.ToString())]));
                }
            }
            if (resources.Count == 0) { return; }

            using var process = Process.GetCurrentProcess();
            string? version = typeof(DatabaseApplication).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion.Split('+', 2)[0];
            var document = new ConnectionFile(process.Id, process.StartTime.ToUniversalTime(), _application,
                [.. resources], context.Environment.Name, version);
            byte[] data = document.Serialize();
            // An oversized inventory must never advertise a partial list or an unreadable file.
            if (!ConnectionFile.TryParse(data, out _))
            {
                throw new IOException(ErrorMessages.ConnectionFileTooLarge);
            }

            PrepareDirectory();
            Sweep();
            var file = new FileInfo(Path.Combine(_directory, FileName));
            if (Write(file, data))
            {
                DatabaseHostingEventSource.Log.ConnectionFilePublished(file, resources.Count);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException
            or Win32Exception or InvalidOperationException)
        {
            DatabaseHostingEventSource.Log.ConnectionFileFailed("publish", exception, _directory);
        }
    }

    internal void Remove()
    {
        FileInfo? file;
        lock (_gate)
        {
            _stopping = true;
            file = _published;
            _published = null;
        }
        if (file is null) { return; }

        try
        {
            RefuseDirectoryLink();
            // FileInfo.Exists also returns false on access errors. Report those separately.
            _ = File.GetAttributes(file.FullName);
            file.Delete();
            DatabaseHostingEventSource.Log.ConnectionFileRemoved(file);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // The file or its directory is already gone.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            DatabaseHostingEventSource.Log.ConnectionFileFailed("remove", exception, _directory);
        }
    }

    private static string FormatEndpoint(IPEndPoint endpoint)
    {
        IPAddress address = endpoint.Address;
        if (address.Equals(IPAddress.Any)) { address = IPAddress.Loopback; }
        if (address.Equals(IPAddress.IPv6Any)) { address = IPAddress.IPv6Loopback; }
        // IPEndPoint formats both the port and the brackets around an IPv6 literal.
        return $"cohesion-db://{new IPEndPoint(address, endpoint.Port)}";
    }

    private void PrepareDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_directory);
            RefuseDirectoryLink();
        }
        else
        {
            Directory.CreateDirectory(_directory, directoryMode);
            RefuseDirectoryLink();
            File.SetUnixFileMode(_directory, directoryMode);
        }
    }

    private void RefuseDirectoryLink()
    {
        if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException(ErrorMessages.ConnectionDirectoryLink);
        }
    }

    private void Sweep()
    {
        Exception? failure = null;
        try
        {
            foreach (string path in Directory.EnumerateFiles(_directory))
            {
                string name = Path.GetFileName(path);
                if (!ConnectionFile.TryGetProcessId(name, out int processId)) { continue; }
                try
                {
                    // A dead PID suffices even for unreadable files. With a live PID, only a
                    // matching, complete JSON document can establish that it was reused.
                    if (!ConnectionFile.IsLive(processId)
                        || (name.EndsWith(".json", StringComparison.Ordinal)
                            && ConnectionFile.TryRead(path, out var file) && file.ProcessId == processId
                            && !ConnectionFile.IsLive(processId, file.ProcessStartTime)))
                    {
                        File.Delete(path);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    failure ??= exception;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failure ??= exception;
        }
        if (failure is not null)
        {
            DatabaseHostingEventSource.Log.ConnectionFileFailed("sweep", failure, _directory);
        }
    }

    private bool Write(FileInfo file, byte[] data)
    {
        string temporary = file.FullName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = fileMode;
        }

        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                created = true;
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(stream.SafeFileHandle, fileMode);
                }
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }

            // The host exposes Started before this hook runs. A stop can win the race to the move.
            lock (_gate)
            {
                if (_stopping) { return false; }
                File.Move(temporary, file.FullName, overwrite: true);
                created = false;
                _published = file;
                return true;
            }
        }
        finally
        {
            if (created) { File.Delete(temporary); }
        }
    }

    private sealed class DebugView
    {
        public DebugView(ConnectionFilePublisher value) { _ = value; }
    }
}
