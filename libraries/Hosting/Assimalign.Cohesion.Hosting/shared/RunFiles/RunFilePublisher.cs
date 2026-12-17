using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Hosting namespace in every consumer (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Hosting.Internal;

// One instance belongs to one application. Each runtime supplies its own sequence, commit
// gate, resource snapshot, generated error messages and diagnostics.
internal abstract class RunFilePublisher<TContext>
{
    private const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;

    private readonly string _application;
    private readonly string _directory;
    private FileInfo? _published;
    private bool _stopping;

    protected RunFilePublisher(string directory, string kind, long sequence)
    {
        _application = Assembly.GetEntryAssembly()?.GetName().Name ?? kind;
        _directory = directory;
        FileName = ConnectionFile.GetFileName(Environment.ProcessId, _application, sequence, web: kind == "web");
    }

    internal string FileName { get; }

    protected abstract Lock Gate { get; }
    protected abstract string DirectoryLinkMessage { get; }
    protected abstract string FileTooLargeMessage { get; }
    protected abstract (string? Environment, ConnectionResource[] Resources) Capture(TContext context);
    protected abstract void Published(FileInfo file, int resourceCount);
    protected abstract void Removed(FileInfo file);
    protected abstract void Failed(string operation, Exception exception, string directory);

    internal void Publish(TContext context)
    {
        try
        {
            var (environment, resources) = Capture(context);
            if (resources.Length == 0) { return; }

            using var process = Process.GetCurrentProcess();
            string? version = typeof(RunFilePublisher<TContext>).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion.Split('+', 2)[0];
            var document = new ConnectionFile(process.Id, process.StartTime.ToUniversalTime(), _application,
                resources, environment, version);
            byte[] data = document.Serialize();
            // An oversized inventory must never advertise a partial list or an unreadable file.
            if (!ConnectionFile.TryParse(data, out _))
            {
                throw new IOException(FileTooLargeMessage);
            }

            PrepareDirectory();
            Sweep();
            var file = new FileInfo(Path.Combine(_directory, FileName));
            if (Write(file, data))
            {
                Published(file, resources.Length);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException
            or Win32Exception or InvalidOperationException)
        {
            Failed("publish", exception, _directory);
        }
    }

    internal void Remove()
    {
        FileInfo? file;
        lock (Gate)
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
            Removed(file);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // The file or its directory is already gone.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Failed("remove", exception, _directory);
        }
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
            throw new IOException(DirectoryLinkMessage);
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
            Failed("sweep", failure, _directory);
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
            lock (Gate)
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
}
