using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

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

    // Listing by name is stable while the engine deletes files.
    internal int CountFiles()
        => Directory.Exists(TempDirectory) ? Directory.GetFiles(TempDirectory, "cohesion-*.ctmp").Length : 0;

    internal long CountBytes()
        => Directory.Exists(TempDirectory) ? new DirectoryInfo(TempDirectory).GetFiles("cohesion-*.ctmp").Sum(file => file.Length) : 0;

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

    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
}
