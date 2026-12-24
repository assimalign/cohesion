using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

namespace Assimalign.Cohesion.FileSystem.Physical.Tests;

using Xunit;

public class PhysicalFileSystemTests
{
    private static string TestRoot => Path.Combine(Path.GetTempPath(), "CohesionPhysicalFsTests", Guid.NewGuid().ToString());

    private IFileSystem CreateFileSystem(string? root = null, bool isReadOnly = false)
    {
        var testRoot = root ?? TestRoot;
        Directory.CreateDirectory(testRoot);

        var factory = new FileSystemFactoryBuilder()
            .AddPhysicalFileSystem("content", options =>
            {
                options.Root = testRoot;
                options.IsReadOnly = isReadOnly;
            })
            .Build();

        return factory.Create("content");
    }

    private void Cleanup(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }
    }

    // ================================================================
    // Factory and Initialization Tests
    // ================================================================

    /// <summary>
    /// Verifies that the configured physical file system reports its registration name.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Factory: Should create file system via factory builder")]
    public void Factory_Create_ShouldReturnFileSystem()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);

        try
        {
            using var factory = new FileSystemFactoryBuilder()
                .AddPhysicalFileSystem("content", options => options.Root = root)
                .Build();

            var fileSystem = factory.Create("content");

            fileSystem.ShouldBeOfType<PhysicalFileSystem>();
            fileSystem.Name.ShouldBe("content");
        }
        finally
        {
            Cleanup(root);
        }
    }

    /// <summary>
    /// Verifies that the factory can create a named provider with the default options.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Factory: Should create with default options")]
    public void Factory_CreateDefault_ShouldReturnFileSystem()
    {
        using var factory = new FileSystemFactoryBuilder()
            .AddPhysicalFileSystem("content")
            .Build();

        var fileSystem = factory.Create("content");

        fileSystem.Name.ShouldBe("content");
        fileSystem.IsReadOnly.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Properties: Should report size information")]
    public void Properties_Size_ShouldReportDriveInfo()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);

        try
        {
            var fileSystem = CreateFileSystem(root);

            Assert.True(fileSystem.Size.Length > 0);
            Assert.True(fileSystem.SpaceAvailable.Length > 0);
            Assert.True(fileSystem.SpaceUsed.Length >= 0);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Properties: RootDirectory should not be null")]
    public void Properties_RootDirectory_ShouldNotBeNull()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);

        try
        {
            var fileSystem = CreateFileSystem(root);

            Assert.NotNull(fileSystem.RootDirectory);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // CreateDirectory Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateDirectory: Should create a directory")]
    public void CreateDirectory_ValidPath_ShouldCreateDirectory()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var dir = fileSystem.CreateDirectory("testdir");

            Assert.NotNull(dir);
            Assert.True(Directory.Exists(Path.Combine(root, "testdir")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateDirectory: Should throw on duplicate")]
    public void CreateDirectory_Duplicate_ShouldThrowConflict()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateDirectory("duplicate");

            var ex = Assert.Throws<FileSystemException>(() => fileSystem.CreateDirectory("duplicate"));
            Assert.Equal(FileSystemErrorCode.Conflict, ex.Code);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateDirectory: Should create nested directories")]
    public void CreateDirectory_Nested_ShouldCreateAllLevels()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var dir = fileSystem.CreateDirectory("level1/level2/level3");

            Assert.NotNull(dir);
            Assert.True(Directory.Exists(Path.Combine(root, "level1", "level2", "level3")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // CreateFile Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateFile: Should create a file")]
    public void CreateFile_ValidPath_ShouldCreateFile()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var file = fileSystem.CreateFile("test.txt");

            Assert.NotNull(file);
            Assert.True(File.Exists(Path.Combine(root, "test.txt")));
            fileSystem.Exists(file.Path).ShouldBeTrue();
            file.Size.Length.ShouldBe(0L);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateFile: The returned file should not remember a state from before a write")]
    public void CreateFile_WrittenAfterwards_ShouldReportTheWrite()
    {
        var root = TestRoot;
        using var fileSystem = CreateFileSystem(root);

        try
        {
            var file = fileSystem.CreateFile("written.txt");
            var path = Path.Combine(root, "written.txt");
            File.WriteAllText(path, "content");
            var written = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, written);

            // Size refreshes the underlying FileInfo, so the timestamp comes first.
            file.UpdatedOn.ShouldBe(written);
            file.Size.Length.ShouldBe(7L);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateFile: Should round-trip a file under an extended-length root past MAX_PATH")]
    public void CreateFile_ExtendedLengthRootPastMaxPath_ShouldRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // "\\?\" is the Win32 extended-length prefix; other platforms have no such form.
        }

        // Arrange
        var root = TestRoot;
        var deepRoot = Path.Combine([root, .. Enumerable.Repeat("directory-segment-0123456789", 9)]);
        Directory.CreateDirectory(deepRoot);
        var fileSystem = CreateFileSystem(@"\\?\" + deepRoot);
        var payload = Encoding.UTF8.GetBytes("extended-length");

        try
        {
            // Act
            var file = fileSystem.CreateFile("payload.txt");
            using (var stream = file.Open(FileMode.Open, FileAccess.Write))
            {
                stream.Write(payload);
            }

            // Assert
            var fullPath = Path.Combine(deepRoot, "payload.txt");
            fullPath.Length.ShouldBeGreaterThan(260);
            fileSystem.RootDirectory.Path.ToString().ShouldNotStartWith("//?/");
            File.ReadAllBytes(fullPath).ShouldBe(payload);
            fileSystem.Exists("payload.txt").ShouldBeTrue();
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateFile: Should throw on duplicate")]
    public void CreateFile_Duplicate_ShouldThrowConflict()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var file = fileSystem.CreateFile("duplicate.txt");
            var content = "keep these bytes"u8.ToArray();
            using (var stream = file.Open(FileMode.Open, FileAccess.Write))
            {
                stream.Write(content);
            }

            var ex = Assert.Throws<FileSystemException>(() => fileSystem.CreateFile("duplicate.txt"));
            Assert.Equal(FileSystemErrorCode.Conflict, ex.Code);
            File.ReadAllBytes(Path.Combine(root, "duplicate.txt")).ShouldBe(content);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateFile: An existing directory should cause a conflict")]
    public void CreateFile_ExistingDirectory_ShouldThrowConflict()
    {
        var root = TestRoot;
        using var fileSystem = CreateFileSystem(root);

        try
        {
            var path = Path.Combine(root, "occupied");
            Directory.CreateDirectory(path);

            var exception = Should.Throw<FileSystemException>(() => fileSystem.CreateFile("occupied"));

            exception.Code.ShouldBe(FileSystemErrorCode.Conflict);
            Directory.Exists(path).ShouldBeTrue();
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CreateFile: Concurrent callers should preserve one winner's content per name")]
    public async Task CreateFile_ConcurrentCallers_ShouldHaveOneWinnerPerName()
    {
        // Arrange
        const int callerCount = 8;
        var root = TestRoot;
        using var fileSystem = CreateFileSystem(root);
        using var start = new Barrier(callerCount);
        // Each race includes creation of a fresh parent chain before the file is opened.
        var races = Enumerable.Range(0, 256)
            .Select(i => (Name: $"race-{i}/a/b/data.bin", Errors: new Exception?[callerCount]))
            .ToArray();

        void CreateFiles(int caller)
        {
            foreach (var (name, errors) in races)
            {
                start.SignalAndWait();
                // Record each outcome so a failure cannot strand the other callers at the next barrier.
                errors[caller] = Record.Exception(() =>
                {
                    var file = fileSystem.CreateFile(name);
                    using var stream = file.Open(FileMode.Open, FileAccess.Write);
                    stream.WriteByte((byte)(caller + 1));
                });
            }
        }

        try
        {
            // Act
            var callers = Enumerable.Range(0, callerCount).Select(caller => Task.Factory.StartNew(
                () => CreateFiles(caller), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            await Task.WhenAll(callers);

            // Assert
            var failures = new List<string>();
            foreach (var (name, errors) in races)
            {
                int successes = errors.Count(error => error is null);
                int conflicts = errors.Count(error => error is FileSystemException { Code: FileSystemErrorCode.Conflict });
                if (successes != 1 || conflicts != callerCount - 1)
                {
                    failures.Add($"{name} had {successes} successes and {conflicts} conflicts");
                    continue;
                }

                int winner = Array.IndexOf(errors, null);
                if (File.ReadAllBytes(Path.Combine(root, name)) is not [var marker] || marker != winner + 1)
                {
                    failures.Add($"{name} lost the winner's byte");
                }
            }

            failures.ShouldBeEmpty($"{failures.Count} of {races.Length} names failed.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // DeleteDirectory Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - DeleteDirectory: Should delete directory")]
    public void DeleteDirectory_Existing_ShouldDelete()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateDirectory("todelete");
            Assert.True(Directory.Exists(Path.Combine(root, "todelete")));

            fileSystem.DeleteDirectory("todelete");

            Assert.False(Directory.Exists(Path.Combine(root, "todelete")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - DeleteDirectory: Should throw when not found")]
    public void DeleteDirectory_NotFound_ShouldThrow()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            Assert.Throws<FileSystemException>(() => fileSystem.DeleteDirectory("nonexistent"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // DeleteFile Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - DeleteFile: Should delete file")]
    public void DeleteFile_Existing_ShouldDelete()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateFile("todelete.txt");
            Assert.True(File.Exists(Path.Combine(root, "todelete.txt")));

            fileSystem.DeleteFile("todelete.txt");

            Assert.False(File.Exists(Path.Combine(root, "todelete.txt")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // Exists Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Exists: Should return true for existing file")]
    public void Exists_ExistingFile_ShouldReturnTrue()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateFile("exists.txt");

            Assert.True(fileSystem.Exists("exists.txt"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Exists: Should return true for existing directory")]
    public void Exists_ExistingDirectory_ShouldReturnTrue()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateDirectory("existsdir");

            Assert.True(fileSystem.Exists("existsdir"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Exists: Should return false for non-existing")]
    public void Exists_NonExisting_ShouldReturnFalse()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            Assert.False(fileSystem.Exists("nope.txt"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // GetInfo / GetFile / GetDirectory Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - GetFile: Should return file info")]
    public void GetFile_Existing_ShouldReturnFile()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateFile("info.txt");

            var file = fileSystem.GetFile("info.txt");

            Assert.NotNull(file);
            Assert.Equal("info.txt", file.Name.ToString());
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - GetDirectory: Should return directory info")]
    public void GetDirectory_Existing_ShouldReturnDirectory()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateDirectory("infodir");

            var dir = fileSystem.GetDirectory("infodir");

            Assert.NotNull(dir);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // File Open/Read/Write Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - File: Should write and read content")]
    public void File_WriteAndRead_ShouldRoundTrip()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var file = fileSystem.CreateFile("content.txt");
            var content = "Hello, Cohesion!"u8.ToArray();

            using (var stream = file.Open(FileMode.Open, FileAccess.Write))
            {
                stream.Write(content, 0, content.Length);
            }

            byte[] readBuffer = new byte[content.Length];
            using (var stream = file.Open(FileMode.Open, FileAccess.Read))
            {
                stream.Read(readBuffer, 0, readBuffer.Length);
            }

            Assert.Equal(content, readBuffer);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - File: Size should reflect written content")]
    public void File_Size_ShouldReflectContent()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var file = fileSystem.CreateFile("sized.txt");
            var content = "12345"u8.ToArray();

            using (var stream = file.Open(FileMode.Open, FileAccess.Write))
            {
                stream.Write(content, 0, content.Length);
            }

            file = fileSystem.GetFile("sized.txt");

            Assert.Equal(5, file.Size.Length);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // CopyFile Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - CopyFile: Should copy file content")]
    public void CopyFile_ValidSource_ShouldCopy()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var file = fileSystem.CreateFile("original.txt");
            var content = "Copy me"u8.ToArray();

            using (var stream = file.Open(FileMode.Open, FileAccess.Write))
            {
                stream.Write(content, 0, content.Length);
            }

            FileSystemPath srcPath = file.Path;
            FileSystemPath destPath = fileSystem.RootDirectory.Path.Join("copy.txt");

            fileSystem.CopyFile(srcPath, destPath);

            Assert.True(File.Exists(Path.Combine(root, "copy.txt")));
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(root, "copy.txt")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // Move Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Move: Should move file")]
    public void Move_File_ShouldRelocate()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateFile("moveme.txt");
            fileSystem.CreateDirectory("dest");

            FileSystemPath srcPath = fileSystem.RootDirectory.Path.Join("moveme.txt");
            FileSystemPath destPath = fileSystem.RootDirectory.Path.Join("dest/moveme.txt");

            fileSystem.Move(srcPath, destPath);

            Assert.False(File.Exists(Path.Combine(root, "moveme.txt")));
            Assert.True(File.Exists(Path.Combine(root, "dest", "moveme.txt")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // ReadOnly Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - ReadOnly: Should throw on write operations")]
    public void ReadOnly_WriteOperations_ShouldThrow()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root, isReadOnly: true);

        try
        {
            Assert.True(fileSystem.IsReadOnly);
            AssertReadOnly(() => fileSystem.CreateDirectory("test"));
            AssertReadOnly(() => fileSystem.CreateFile("test.txt"));
            AssertReadOnly(() => fileSystem.DeleteDirectory("test"));
            AssertReadOnly(() => fileSystem.DeleteFile("test.txt"));
        }
        finally
        {
            Cleanup(root);
        }

        static void AssertReadOnly(Action action)
        {
            var exception = Assert.Throws<FileSystemException>(action);
            Assert.Equal(FileSystemErrorCode.ReadOnly, exception.Code);
        }
    }

    // ================================================================
    // Enumeration Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Enumerate: Should list created entries")]
    public void Enumerate_WithEntries_ShouldListAll()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateDirectory("dir1");
            fileSystem.CreateDirectory("dir2");
            fileSystem.CreateFile("file1.txt");

            var entries = fileSystem.EnumerateFileSystem().ToList();

            Assert.Equal(3, entries.Count);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - RootDirectory: GetFiles should list files")]
    public void RootDirectory_GetFiles_ShouldReturnFiles()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateFile("a.txt");
            fileSystem.CreateFile("b.txt");
            fileSystem.CreateDirectory("subdir");

            var files = fileSystem.RootDirectory.GetFiles().ToList();

            Assert.Equal(2, files.Count);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - RootDirectory: GetDirectories should list directories")]
    public void RootDirectory_GetDirectories_ShouldReturnDirectories()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.CreateDirectory("sub1");
            fileSystem.CreateDirectory("sub2");
            fileSystem.CreateFile("file.txt");

            var dirs = fileSystem.RootDirectory.GetDirectories().ToList();

            Assert.Equal(2, dirs.Count);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // Directory Operations Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Directory: CreateFile via directory should work")]
    public void Directory_CreateFile_ShouldCreateInSubdir()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var dir = fileSystem.CreateDirectory("subdir");

            var file = dir.CreateFile("nested.txt");

            Assert.NotNull(file);
            Assert.True(File.Exists(Path.Combine(root, "subdir", "nested.txt")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Directory: CreateDirectory via directory should work")]
    public void Directory_CreateDirectory_ShouldCreateSubdir()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var dir = fileSystem.CreateDirectory("parent");

            var child = dir.CreateDirectory("child");

            Assert.NotNull(child);
            Assert.True(Directory.Exists(Path.Combine(root, "parent", "child")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // Timestamps Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Timestamps: Should have valid creation time")]
    public void Timestamps_CreatedOn_ShouldBeRecent()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var before = DateTime.UtcNow.AddSeconds(-2);

            var file = fileSystem.CreateFile("timed.txt");
            var info = fileSystem.GetFile("timed.txt");

            Assert.True(info.CreatedOn >= before);
            Assert.True(info.UpdatedOn >= before);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // SetAttributes Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - SetAttributes: Should set file attributes")]
    public void SetAttributes_File_ShouldApply()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            var file = fileSystem.CreateFile("attrs.txt");
            var info = fileSystem.GetInfo("attrs.txt");

            info.SetAttributes(FileAttributes.ReadOnly);

            var updated = fileSystem.GetInfo("attrs.txt");
            Assert.True((updated.Attributes & FileAttributes.ReadOnly) != 0);

            // Cleanup attribute so file can be deleted
            info.SetAttributes(FileAttributes.Normal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ================================================================
    // Dispose Tests
    // ================================================================

    [Fact(DisplayName = "Cohesion Test [PhysicalFileSystem] - Dispose: Should not throw")]
    public void Dispose_ShouldNotThrow()
    {
        var root = TestRoot;
        Directory.CreateDirectory(root);
        var fileSystem = CreateFileSystem(root);

        try
        {
            fileSystem.Dispose();
        }
        finally
        {
            Cleanup(root);
        }
    }
}
