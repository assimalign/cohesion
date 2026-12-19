using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Hosting namespace in every consumer (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Hosting.Internal;

/// <summary>
/// The layout of <c>~/.cohesion/run/</c> and the read side that IDE tools use.
/// </summary>
/// <remarks>
/// <code>
/// ~/.cohesion/run/                              0700
///   48213-BookStore.Api.web/                    0700, one per host instance
///     manifest.json                             0600, written last
///     web.json                                  0600
///   48377-BookStore.Data.database/
///     manifest.json
///     database.json
///   48377-BookStore.Data.database.1/            a second Database host in the same process
/// </code>
/// Stateless statics only, so the file is safe to link into several assemblies.
/// </remarks>
internal static class DevelopmentDirectory
{
    /// <summary>
    /// Gets <c>~/.cohesion/run</c>, or <see langword="null"/> when the user profile is unknown.
    /// </summary>
    internal static string? DefaultRoot
    {
        get
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return profile.Length == 0 ? null : Path.Combine(profile, ".cohesion", "run");
        }
    }

    /// <summary>
    /// Gets the folder name <c>&lt;pid&gt;-&lt;application&gt;.&lt;host&gt;[.&lt;sequence&gt;]</c>. The
    /// application is cut to 64 characters, and characters outside letters, digits, <c>.</c>,
    /// <c>_</c> and <c>-</c> become <c>_</c>. Sequence 0 adds no suffix.
    /// </summary>
    internal static string GetFolderName(int processId, string application, string host, long sequence)
    {
        Span<char> name = stackalloc char[Math.Min(application.Length, 64)];
        for (int i = 0; i < name.Length; i++)
        {
            char c = application[i];
            name[i] = char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_';
        }
        return sequence == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{processId}-{name}.{host}")
            : string.Create(CultureInfo.InvariantCulture, $"{processId}-{name}.{host}.{sequence}");
    }

    /// <summary>
    /// Reads the leading process ID of a folder name, so the sweep needs no manifest to delete the
    /// folder of a dead process.
    /// </summary>
    internal static bool TryGetProcessId(string folderName, out int processId)
    {
        processId = 0;
        int digits = folderName.AsSpan().IndexOfAnyExceptInRange('0', '9');
        return digits > 0 && folderName[digits] == '-'
            && int.TryParse(folderName.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out processId)
            && processId > 0;
    }

    /// <summary>
    /// Returns whether <paramref name="processId"/> is alive and, when a start time is given, is
    /// still the same process (two seconds of tolerance). Never says "dead" on uncertainty.
    /// </summary>
    internal static bool IsLive(int processId, DateTime? processStartTime = null)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            // Linux derives process start times from boot time. Separate processes can
            // observe slightly different values even for the same process.
            return processStartTime is null
                || (process.StartTime.ToUniversalTime() - processStartTime.Value).Duration() <= TimeSpan.FromSeconds(2);
        }
        catch (ArgumentException)
        {
            return false; // No such PID.
        }
        catch (InvalidOperationException)
        {
            return false; // The process exited between lookup and reading StartTime.
        }
        catch (Exception exception) when (exception is Win32Exception or UnauthorizedAccessException or IOException or NotSupportedException)
        {
            // An inaccessible process may still own the folder. Never delete on uncertainty.
            return true;
        }
    }

    /// <summary>
    /// Lists the development folders under <paramref name="root"/>: directories whose name starts
    /// with a process ID. Skips links.
    /// </summary>
    internal static IEnumerable<string> EnumerateFolders(string root)
    {
        var directory = new DirectoryInfo(root);
        if (!directory.Exists || IsLink(directory)) { yield break; }

        foreach (DirectoryInfo folder in directory.EnumerateDirectories())
        {
            if (TryGetProcessId(folder.Name, out _) && !IsLink(folder))
            {
                yield return folder.FullName;
            }
        }
    }

    /// <summary>
    /// Reads <paramref name="fileName"/> from a development folder when its manifest lists it.
    /// The same bounds as the manifest apply (no link, at most
    /// <see cref="DevelopmentFile.MaxContentBytes"/>, not writable by group or others).
    /// Liveness is the caller's check, so a tool can cache it.
    /// </summary>
    internal static bool TryReadFile(string folder, string fileName,
        [NotNullWhen(true)] out DevelopmentManifest? manifest, [NotNullWhen(true)] out byte[]? content)
        => TryReadFile(folder, fileName, requireLive: false, out manifest, out content);

    // IDE scans can skip opening any content for a stale process.
    internal static bool TryReadFile(string folder, string fileName, bool requireLive,
        [NotNullWhen(true)] out DevelopmentManifest? manifest, [NotNullWhen(true)] out byte[]? content)
    {
        content = null;
        return DevelopmentManifest.TryRead(folder, out manifest) && manifest.Lists(fileName)
            && (!requireLive || TryGetProcessId(Path.GetFileName(folder), out int processId)
                && processId == manifest.ProcessId && IsLive(processId, manifest.ProcessStartTime))
            && TryReadBytes(folder, fileName, DevelopmentFile.MaxContentBytes, out content);
    }

    private static bool IsLink(FileSystemInfo entry)
        => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    // Unlinking a FIFO or socket never opens it, so any entry that is neither a directory nor a
    // link may go. A link is skipped so that cleanup never reaches a target outside the folder.
    internal static bool CanDeleteFile(string path)
        => (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    // Bound the read itself, even if the path is replaced between the stat and the open.
    internal static bool TryReadBytes(string folder, string fileName, int maxBytes, [NotNullWhen(true)] out byte[]? content)
    {
        content = null;
        var directory = new DirectoryInfo(folder);
        if (!directory.Exists || IsLink(directory) || directory.Parent is not { } root || IsLink(root))
        {
            return false;
        }

        var info = new FileInfo(Path.Combine(folder, fileName));
        if (!info.Exists || IsLink(info) || info.Length is <= 0 || info.Length > maxBytes)
        {
            return false;
        }

        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (!OperatingSystem.IsWindows()
            && (File.GetUnixFileMode(stream.SafeFileHandle) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            return false;
        }

        long length = stream.Length;
        if (length <= 0 || length > maxBytes)
        {
            return false;
        }

        byte[] bytes = new byte[length];
        if (stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length || stream.ReadByte() != -1)
        {
            return false;
        }

        content = bytes;
        return true;
    }

    /// <summary>
    /// Removes profile paths from a file-system message before it reaches an event.
    /// Call only inside the consuming event source's IsEnabled check.
    /// </summary>
    internal static string GetFailureMessage(Exception exception, string root)
    {
        string message = exception.Message.Replace(root + Path.DirectorySeparatorChar, string.Empty, StringComparison.Ordinal)
            .Replace(root, "run", StringComparison.Ordinal);
        return message.Contains(Path.DirectorySeparatorChar) || message.Contains(Path.AltDirectorySeparatorChar)
            ? "The development file path is unavailable." : message;
    }
}
