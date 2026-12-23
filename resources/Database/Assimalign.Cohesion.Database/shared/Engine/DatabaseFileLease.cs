using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Microsoft.Win32.SafeHandles;

// Deviates from RootNamespace because each model compiles its own file-system engine.
namespace Assimalign.Cohesion.Database;

// Only automatic cleanup requires positive proof. A caller classifying the directory
// or explicitly dropping it can also work from a fresh listing without locks.
internal sealed class DatabaseFileLease
{
    private readonly string _name;
    private readonly Dictionary<string, FileInfo> _files;
    private readonly Dictionary<string, FileStream>? _held;

    private DatabaseFileLease(string name, Dictionary<string, FileInfo> files, Dictionary<string, FileStream>? held)
    {
        _name = name;
        _files = files;
        _held = held;
    }

    internal IEnumerable<string> Names => _files.Keys;

    internal long? Length(string key)
        => _held is null ? _files.GetValueOrDefault(key)?.Length : _held.GetValueOrDefault(key)?.Length;

    // Inspection reads the very file whose name the restart would unlink.
    internal FileStream? HeldFile(string key) => _held?.GetValueOrDefault(key);

    internal Dictionary<string, FileStream> RequireExclusive()
        => _held ?? throw DatabaseException.CreateEngineFailure("CK06004",
            string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseFilesNoExclusiveLocks, _name));

    private static FileAttributes? Lookup(string name, string path)
    {
        try
        {
            try { return File.GetAttributes(path); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!OperatingSystem.IsWindows()) { return null; }
            }

            // On Windows only an open distinguishes a missing path from one behind a looping link.
            SafeFileHandle handle;
            try { handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
            using (handle) { return File.GetAttributes(handle); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw UnsafeDirectory(name, error);
        }
    }

    internal static bool FileExists(string name, string path)
        => Lookup(name, path) is { } attributes && (attributes & FileAttributes.Directory) == 0;

    internal static bool DirectoryExists(string name, string path)
    {
        if (Lookup(name, path) is not { } attributes) { return false; }
        // On Unix a failed lookup of a link's target can return the link's own
        // attributes without an error. A non-directory cannot prove absence.
        if ((attributes & FileAttributes.Directory) == 0) { throw UnsafeDirectory(name); }
        return true;
    }

    // A storage name follows the name rule and is lower case, so listing skips
    // case variants made outside the engine (#1392).
    // Enumerating only directories can silently omit a link whose target lookup
    // failed. Looking up the primary below each storage name distinguishes that
    // failure from an entry with no data file.
    internal static IEnumerable<string> FindDatabases(string rootPath, string set)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(rootPath))
        {
            string name = Path.GetFileName(entry);
            if (DatabaseFileNames.IsStorageName(name) && FileExists(name, DatabaseFileNames.GetFiles(entry, set).Data))
            {
                yield return name;
            }
        }
    }

    // Only a busy check can ignore unrelated entries. Cleanup always inspects the entire directory.
    internal static void CheckBusy(string name, string directory, Func<string, bool> belongsToDatabase)
        => Inspect(name, directory, belongsToDatabase, static _ => { });

    internal static void WithFiles(string name, string directory, Action<DatabaseFileLease> action)
        => Inspect(name, directory, null, action);

    // The same refusals for links and other entries as WithFiles, with no file opened.
    internal static void WithListing(string name, string directory, Action<DatabaseFileLease> action)
        => action(new DatabaseFileLease(name, ListFiles(name, directory, null), null));

    private static void Inspect(string name, string directory, Func<string, bool>? include, Action<DatabaseFileLease> action)
    {
        var held = new Dictionary<string, FileStream>(StringComparer.Ordinal);
        try
        {
            var files = ListFiles(name, directory, include);
            foreach (var (key, file) in files)
            {
                var handle = Open(name, file.FullName);
                held.Add(key, handle);
                if (!LockIsEffective(file.FullName))
                {
                    // One unverified file invalidates the proof for the whole set. Release
                    // even the effective locks before reading the unprotected directory.
                    foreach (var stream in held.Values) { stream.Dispose(); }
                    held.Clear();
                    action(new DatabaseFileLease(name, ListFiles(name, directory, include), null));
                    return;
                }
            }

            // Check entries a second time with all handles held. The restart predicates
            // read lengths and creation evidence from these handles up to the last unlink.
            files = ListFiles(name, directory, include);
            if (files.Count != held.Count) { throw Busy(name); }
            foreach (string key in files.Keys)
            {
                if (!held.ContainsKey(key)) { throw Busy(name); }
            }
            action(new DatabaseFileLease(name, files, held));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw UnsafeDirectory(name, error);
        }
        finally
        {
            foreach (var file in held.Values) { file.Dispose(); }
        }
    }

    // Windows also marks ordinary filter-managed files and directories as reparse points.
    internal static bool IsLink(FileSystemInfo entry)
        => (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.LinkTarget is not null;

    private static Dictionary<string, FileInfo> ListFiles(string name, string directory, Func<string, bool>? include)
    {
        var folder = new DirectoryInfo(directory);
        // Only the busy check of a complete database follows its directory and sidecars.
        // Opening the path below then takes the lock on the same target as the engine.
        if (include is null && IsLink(folder)) { throw UnsafeDirectory(name); }
        var files = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (include is not null && !include(entry.Name)) { continue; }
            if (entry is not FileInfo file || IsLink(file) && (include is null || file.Extension is not (".log" or ".bak")))
            {
                throw UnsafeDirectory(name);
            }
            files.Add(entry.Name, file);
        }
        return files;
    }

    internal static bool IsSharingConflict(IOException error)
        => OperatingSystem.IsWindows() ? (error.HResult & 0xffff) is 32 or 33 : error.HResult is 11 or 35;

    private static FileStream Open(string name, string path)
    {
        // Windows permits cooperating readers and deletion through the path. Omitting
        // FileShare.Write conflicts with existing writers and keeps new writers out.
        // On Unix FileShare.None requests LOCK_EX. The probe checks whether that excludes an engine.
        bool windows = OperatingSystem.IsWindows();
        try
        {
            return new FileStream(path, FileMode.Open, windows ? FileAccess.Read : FileAccess.ReadWrite,
                windows ? FileShare.Read | FileShare.Delete : FileShare.None, bufferSize: 1);
        }
        catch (IOException error) when (IsSharingConflict(error))
        {
            throw Busy(name, error);
        }
    }

    private static bool LockIsEffective(string path)
    {
        if (OperatingSystem.IsWindows()) { return true; }
        // Probe with an engine's access and sharing. On NFS, SMB and CIFS .NET
        // can lock an exclusive handle while leaving this engine handle unlocked.
        try { using var probe = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read); }
        catch (IOException error) when (error.HResult is 11 or 35) { return true; }
        return false;
    }

    // Closing the handles completes Windows delete-pending files. A concurrent new
    // entry causes a nonrecursive directory removal to fail without touching that entry.
    internal static void RemoveDirectory(string name, string directory)
    {
        try { Directory.Delete(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw UnsafeDirectory(name, error);
        }
    }

    internal static void Drop(string name, string directory, string set)
    {
        if (!DirectoryExists(name, directory)) { return; }
        WithFiles(name, directory, lease =>
        {
            // Remove identity before any sidecars so a partial drop cannot reopen.
            string primary = DatabaseFileNames.GetFiles(string.Empty, set).Data;
            if (lease._files.TryGetValue(primary, out var data)) { File.Delete(data.FullName); }
            foreach (var (key, file) in lease._files)
            {
                if (key != primary) { File.Delete(file.FullName); }
            }
        });
        RemoveDirectory(name, directory);
    }

    internal static DatabaseException Busy(string name, Exception? error = null)
        => DatabaseException.CreateEngineFailure("CK06008",
            string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseFilesBusy, name), error);

    internal static DatabaseException UnsafeDirectory(string name, Exception? error = null)
        => DatabaseException.CreateEngineFailure("CK06004",
            string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseFilesInspectionFailed, name), error);
}
