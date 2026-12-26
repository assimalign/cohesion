using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

using Shouldly;

// Shared source uses the Database namespace so each model can run its own test assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// The root directory of a file engine whose undo spills: counts the spill files, makes them
/// impossible to write, and copies the databases as a crash at this moment would leave them.
/// </summary>
internal sealed class SpillRoot : IDisposable
{
    private readonly string _model;

    internal SpillRoot(string model)
    {
        _model = model;
        DirectoryPath = Directory.CreateTempSubdirectory("cohesion-spill-").FullName;
    }

    internal string DirectoryPath { get; }

    internal string TempDirectory => Path.Combine(DirectoryPath, ".cohesion-temp", _model);

    internal int CountFiles() => ListFiles().Count(path => !IsDeleted(path));

    // Windows lists the size an open file had at its last flush. A query by path gets the real one.
    internal long CountBytes() => ListFiles().Select(path => new FileInfo(path)).Sum(file => file.Exists ? file.Length : 0);

    // Listing by name is stable while the engine deletes files.
    private string[] ListFiles() => Directory.Exists(TempDirectory) ? Directory.GetFiles(TempDirectory, "cohesion-*.ctmp") : [];

    // Windows keeps the name of a deleted file while another process, such as a virus scanner, has
    // it open, and denies access to it. A file the engine still has is a sharing violation instead.
    private static bool IsDeleted(string path)
    {
        if (!OperatingSystem.IsWindows()) { return false; }
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or FileNotFoundException) { return true; }
        catch (IOException) { return false; }
    }

    // A regular file in the place of the temporary directory's parent refuses the first spill.
    internal string Block()
    {
        string path = Path.Combine(DirectoryPath, ".cohesion-temp");
        File.WriteAllText(path, "blocked");
        return path;
    }

    // Empties every spill file behind the engine's back, as a lost temporary disk does.
    internal void LoseFiles()
    {
        // Every .NET open asks for a lock on Unix, and the engine holds one.
        using var process = Process.Start("sh", ["-c", "for file in \"$0\"/cohesion-*.ctmp; do : > \"$file\"; done", TempDirectory])!;
        process.WaitForExit();
        process.ExitCode.ShouldBe(0);
    }

    // The caller keeps the background writers idle, so no file changes while it is copied.
    internal SpillRoot CopyAsCrash()
    {
        var copy = new SpillRoot(_model);
        if (!OperatingSystem.IsWindows())
        {
            // Every .NET open asks for a lock here, and the engine holds an exclusive one.
            using var process = Process.Start("cp", ["-R", DirectoryPath + "/.", copy.DirectoryPath])!;
            process.WaitForExit();
            process.ExitCode.ShouldBe(0);
            return copy;
        }
        foreach (string source in Directory.GetFiles(DirectoryPath, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains(".cohesion-temp", StringComparison.Ordinal)))
        {
            string target = Path.Combine(copy.DirectoryPath, Path.GetRelativePath(DirectoryPath, source));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var reader = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var writer = File.Create(target);
            reader.CopyTo(writer);
        }
        // A spill file can not be read by another handle here, so the copy gets files of its own.
        Directory.CreateDirectory(copy.TempDirectory);
        for (int i = CountFiles(); i > 0; i--)
        {
            File.WriteAllBytes(Path.Combine(copy.TempDirectory, $"cohesion-{Guid.NewGuid():N}.ctmp"), new byte[20_000]);
        }
        return copy;
    }

    public void Dispose()
    {
        // On Windows the name of a deleted file can outlive it, see IsDeleted.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 100 && (error is IOException or UnauthorizedAccessException))
            { Thread.Sleep(50); }
        }
    }
}
