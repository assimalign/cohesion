using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Hosting namespace in every consumer (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Hosting.Internal;

/// <summary>
/// Publishes one host's development files into its own folder under <c>~/.cohesion/run/</c> after
/// the host starts in the Local environment, and removes the folder when the host stops.
/// </summary>
/// <remarks>
/// <para>
/// One instance belongs to one host instance. The host says what to write (<see cref="Collect"/>)
/// and how to report (<see cref="Published"/>, <see cref="Removed"/>, <see cref="Failed"/>). This
/// class owns where and how: folder and file modes, link refusal, size caps, atomic writes, the
/// manifest, the sweep of dead processes' folders, and removal.
/// </para>
/// <para>
/// The folder is per host, not per process. Web.Hosting and Database.Hosting each compile their
/// own copy of this source, so two hosts in one process could share one manifest only through
/// process-global state, which shared source may not hold.
/// </para>
/// <para>
/// Order matters for readers. Publish writes every file, then the manifest. Remove deletes the
/// manifest, then the files. A reader that finds a manifest can trust what it lists.
/// </para>
/// </remarks>
internal abstract class DevelopmentFilePublisher<TContext>
{
    private const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;

    private readonly string _root;
    private readonly string _host;
    private readonly string _application;
    private DirectoryInfo? _published;
    private string[] _fileNames = [];
    private bool _stopping;

    /// <param name="root">Usually <see cref="DevelopmentDirectory.DefaultRoot"/>; tests pass a temporary folder.</param>
    /// <param name="host">A lowercase token naming the host kind: <c>web</c> or <c>database</c>.</param>
    /// <param name="sequence">0 for the first host of this kind in the process, then 1, 2, ...</param>
    protected DevelopmentFilePublisher(string root, string host, long sequence)
    {
        _root = root;
        _host = host;
        _application = Assembly.GetEntryAssembly()?.GetName().Name ?? host;
        FolderName = DevelopmentDirectory.GetFolderName(Environment.ProcessId, _application, host, sequence);
    }

    internal string FolderName { get; }

    /// <summary>
    /// The host's lock. A field here would put a lock object in shared source.
    /// </summary>
    protected abstract Lock Gate { get; }

    protected abstract string DirectoryLinkMessage { get; }

    protected abstract string FileTooLargeMessage { get; }

    /// <summary>
    /// Returns the environment name and the files to publish. No files means nothing is published.
    /// </summary>
    protected abstract (string? Environment, DevelopmentFile[] Files) Collect(TContext context);

    protected abstract void Published(DirectoryInfo folder, int fileCount);

    protected abstract void Removed(DirectoryInfo folder);

    protected abstract void Failed(string operation, Exception exception, string root);

    /// <summary>
    /// Called once the host has started. Never throws for a file-system failure: it reports
    /// through <see cref="Failed"/> and the host keeps running.
    /// </summary>
    internal void Publish(TContext context)
    {
        try
        {
            var (environment, files) = Collect(context);
            if (files.Length == 0) { return; }
            Validate(files);

            DevelopmentManifest manifest = CreateManifest(environment, files);
            byte[] manifestBytes = manifest.Serialize();

            if (!DevelopmentManifest.TryParse(manifestBytes, out _))
            {
                throw new IOException(FileTooLargeMessage);
            }

            PrepareRoot();
            Sweep();
            DirectoryInfo folder = PrepareFolder();
            bool committed = false;
            try
            {
                foreach (DevelopmentFile file in files)
                {
                    WriteFile(folder, file.Name, file.Content);
                }
                // Remember exactly the names we published, even if the manifest is replaced.
                _fileNames = manifest.Files;
                committed = Commit(folder, manifestBytes);
            }
            finally
            {
                if (!committed) { DeleteFolder(folder, manifest.Files); }
            }
            if (committed) { Published(folder, files.Length); }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException
            or Win32Exception or InvalidOperationException)
        {
            Failed("publish", exception, _root);
        }
    }

    /// <summary>
    /// Called when the host starts stopping. A publish still in flight sees the stop and commits nothing.
    /// </summary>
    internal void Remove()
    {
        DirectoryInfo? folder;
        lock (Gate)
        {
            _stopping = true;
            folder = _published;
            _published = null;
        }
        if (folder is null) { return; }

        try
        {
            DeleteFolder(folder, _fileNames);
            Removed(folder);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // The folder is already gone.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Failed("remove", exception, _root);
        }
    }

    private void Validate(DevelopmentFile[] files)
    {
        if (files.Length > DevelopmentManifest.MaxFiles) { throw new IOException(FileTooLargeMessage); }
        for (int i = 0; i < files.Length; i++)
        {
            DevelopmentFile file = files[i];
            bool valid = DevelopmentFile.IsValidName(file.Name);
            Debug.Assert(valid);
            if (!valid || file.Content.Length > DevelopmentFile.MaxContentBytes)
            {
                throw new IOException(FileTooLargeMessage);
            }
            for (int j = 0; j < i; j++)
            {
                if (files[j].Name == file.Name) { throw new IOException(FileTooLargeMessage); }
            }
        }
    }

    private DevelopmentManifest CreateManifest(string? environment, DevelopmentFile[] files)
    {
        using var process = Process.GetCurrentProcess();
        string? version = typeof(DevelopmentFilePublisher<TContext>).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+', 2)[0];
        return new DevelopmentManifest(process.Id, process.StartTime.ToUniversalTime(), _application, _host,
            Array.ConvertAll(files, static file => file.Name), environment, version);
    }

    private void PrepareRoot() => PrepareDirectory(_root);

    private DirectoryInfo PrepareDirectory(string path)
    {
        var folder = OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, directoryMode);
        RefuseDirectoryLink(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, directoryMode);
        }
        return folder;
    }

    private void RefuseDirectoryLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException(DirectoryLinkMessage);
        }
    }

    private void Sweep()
    {
        Exception? failure = null;
        try
        {
            foreach (string path in DevelopmentDirectory.EnumerateFolders(_root))
            {
                if (!DevelopmentDirectory.TryGetProcessId(Path.GetFileName(path), out int processId)) { continue; }
                try
                {
                    // A dead PID suffices even for an interrupted publish. A live PID needs
                    // a complete, matching manifest to establish that it was reused.
                    if (!DevelopmentDirectory.IsLive(processId)
                        || DevelopmentManifest.TryRead(path, out var manifest) && manifest.ProcessId == processId
                            && !DevelopmentDirectory.IsLive(processId, manifest.ProcessStartTime))
                    {
                        DeleteFolder(new DirectoryInfo(path));
                    }
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Another publisher or the owner removed it.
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
        if (failure is not null) { Failed("sweep", failure, _root); }
    }

    private DirectoryInfo PrepareFolder()
    {
        var folder = PrepareDirectory(Path.Combine(_root, FolderName));
        // An interrupted publish under a reused PID might not have reached the manifest.
        DeleteFiles(folder);
        return folder;
    }

    private void DeleteFolder(DirectoryInfo folder, string[]? names = null)
    {
        RefuseDirectoryLink(_root);
        RefuseDirectoryLink(folder.FullName);
        DeleteFiles(folder, names);
        folder.Delete();
    }

    private static void DeleteFiles(DirectoryInfo folder, string[]? names = null)
    {
        DeleteFile(Path.Combine(folder.FullName, DevelopmentManifest.FileName));
        if (names is null)
        {
            foreach (FileInfo file in folder.EnumerateFiles()) { DeleteFile(file.FullName); }
        }
        else
        {
            foreach (string name in names) { DeleteFile(Path.Combine(folder.FullName, name)); }
        }
    }

    private static void DeleteFile(string path)
    {
        try
        {
            if (DevelopmentDirectory.CanDeleteFile(path))
            {
                File.Delete(path);
            }
        }
        catch (FileNotFoundException)
        {
            // An incomplete publish or an already removed file.
        }
    }

    private static void WriteFile(DirectoryInfo folder, string name, byte[] content)
    {
        string? temporary = WriteTemporary(folder, name, content);
        try
        {
            File.Move(temporary, Path.Combine(folder.FullName, name), overwrite: true);
            temporary = null;
        }
        finally
        {
            if (temporary is not null) { File.Delete(temporary); }
        }
    }

    private bool Commit(DirectoryInfo folder, byte[] manifest)
    {
        string? temporary = WriteTemporary(folder, DevelopmentManifest.FileName, manifest);
        try
        {
            // The host exposes Started before this hook runs. Stop can win the race to the move.
            lock (Gate)
            {
                if (_stopping) { return false; }
                File.Move(temporary, Path.Combine(folder.FullName, DevelopmentManifest.FileName), overwrite: true);
                temporary = null;
                _published = folder;
                return true;
            }
        }
        finally
        {
            if (temporary is not null) { File.Delete(temporary); }
        }
    }

    private static string WriteTemporary(DirectoryInfo folder, string name, byte[] content)
    {
        string temporary = Path.Combine(folder.FullName, name) + "." + Guid.NewGuid().ToString("N") + ".tmp";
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
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            created = false;
            return temporary;
        }
        finally
        {
            if (created) { File.Delete(temporary); }
        }
    }
}
