using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Hosting.Tests;

public sealed class DevelopmentFilePublisherTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("cohesion-development-");

    public void Dispose() => _root.Delete(recursive: true);

    [Theory(DisplayName = "Cohesion Test [Hosting] - Publish: All files precede the manifest and a racing stop prevents the move")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publish_WhileWaitingToCommit_ShouldRespectStopAsync(bool stop)
    {
        // Arrange
        var publisher = new TestDevelopmentFilePublisher(_root.FullName);
        string folder = publisher.Folder;
        DevelopmentFile[] files = [new("one.json", """{"schema":1}"""u8.ToArray()), new("two.txt", "two"u8.ToArray())];

        // Act
        Task publish;
        lock (publisher.CommitGate)
        {
            publish = Task.Run(() => publisher.Publish(files));
            // Pause exactly at the last rename. The publisher cannot make the manifest
            // visible until this thread releases the gate.
            SpinWait.SpinUntil(() => Directory.Exists(folder) && Directory.EnumerateFiles(folder, "manifest.json.*.tmp").Any(),
                TimeSpan.FromSeconds(15)).ShouldBeTrue();
            DevelopmentManifest.TryRead(folder, out _).ShouldBeFalse();
            foreach (var file in files) { File.ReadAllBytes(Path.Combine(folder, file.Name)).ShouldBe(file.Content); }
            if (stop) { publisher.Remove(); }
        }
        await publish;

        // Assert
        publisher.Failures.ShouldBeEmpty();
        publisher.FileCount.ShouldBe(stop ? 0 : files.Length);
        if (!stop)
        {
            foreach (var file in files)
            {
                DevelopmentDirectory.TryReadFile(folder, file.Name, out var manifest, out var content).ShouldBeTrue();
                manifest.ShouldNotBeNull().Files.ShouldBe(["one.json", "two.txt"]);
                content.ShouldBe(file.Content);
            }
            publisher.Remove();
            publisher.Remove();
            publisher.Removals.ShouldBe(1);
        }
        _root.GetFileSystemInfos().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - Publish: Hosts in the same process own independent folders")]
    public void Publish_SeparateHosts_ShouldKeepIndependentFolders()
    {
        // Arrange
        var first = new TestDevelopmentFilePublisher(_root.FullName, "database");
        var second = new TestDevelopmentFilePublisher(_root.FullName, "database", 1);
        var web = new TestDevelopmentFilePublisher(_root.FullName, "web");
        byte[] content = """{"schema":1}"""u8.ToArray();

        // Act
        first.Publish([new("database.json", content)]);
        second.Publish([new("database.json", content)]);
        web.Publish([new("web.json", content)]);

        // Assert
        _root.GetDirectories().Length.ShouldBe(3);
        first.FolderName.ShouldEndWith(".database", Case.Sensitive);
        second.FolderName.ShouldBe(first.FolderName + ".1");
        web.FolderName.ShouldEndWith(".web", Case.Sensitive);
        first.Remove();
        DevelopmentDirectory.TryReadFile(second.Folder, "database.json", out _, out _).ShouldBeTrue();
        DevelopmentDirectory.TryReadFile(web.Folder, "web.json", out _, out _).ShouldBeTrue();
        second.Remove();
        web.Remove();
        _root.GetFileSystemInfos().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - Publish: Each invalid set fails before creating a folder")]
    public void Publish_InvalidSet_ShouldLeaveNothing()
    {
        // Arrange
        var publisher = new TestDevelopmentFilePublisher(_root.FullName);
        var file = new DevelopmentFile("one", [1]);
        DevelopmentFile[][] invalid =
        [
            [file, new("two", new byte[DevelopmentFile.MaxContentBytes + 1])],
            [file, file],
            [.. Enumerable.Range(0, DevelopmentManifest.MaxFiles + 1).Select(i => new DevelopmentFile($"file-{i}", [1]))],
#if !DEBUG
            // The Debug assertion diagnoses a host bug before the runtime guard runs.
            [file, new("../escape", [1])],
#endif
        ];

        // Act
        publisher.Publish([]);
        foreach (var files in invalid) { publisher.Publish(files); }

        // Assert
        _root.GetFileSystemInfos().ShouldBeEmpty();
        publisher.FileCount.ShouldBe(0);
        publisher.Failures.Count.ShouldBe(invalid.Length);
        foreach (var (operation, exception) in publisher.Failures)
        {
            operation.ShouldBe("publish");
            exception.ShouldBeOfType<IOException>().Message.ShouldBe("Format limits");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - Remove: A missing folder is already clean")]
    public void Remove_MissingFolder_ShouldNotFail()
    {
        // Arrange
        var publisher = new TestDevelopmentFilePublisher(_root.FullName);
        publisher.Publish([new("one", [1])]);
        Directory.Delete(publisher.Folder, recursive: true);

        // Act
        publisher.Remove();

        // Assert
        publisher.Failures.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - Remove: Delete only the advertised files even if the manifest changes")]
    public void Remove_ChangedManifest_ShouldKeepUnpublishedFiles()
    {
        // Arrange
        var publisher = new TestDevelopmentFilePublisher(_root.FullName);
        publisher.Publish([new("one", [1])]);
        string other = Path.Combine(publisher.Folder, "other");
        File.WriteAllText(other, "untouched");
        string path = Path.Combine(publisher.Folder, DevelopmentManifest.FileName);
        File.WriteAllText(path, "{}");

        // Act
        publisher.Remove();

        // Assert
        File.Exists(path).ShouldBeFalse();
        File.Exists(Path.Combine(publisher.Folder, "one")).ShouldBeFalse();
        File.ReadAllText(other).ShouldBe("untouched");
        publisher.Failures.ShouldHaveSingleItem().Operation.ShouldBe("remove");
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - Publish: A linked host folder cannot redirect a publish or a read")]
    public void Publish_LinkedHostFolder_ShouldLeaveTargetUntouched()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var target = _root.CreateSubdirectory("target");
        var publisher = new TestDevelopmentFilePublisher(_root.FullName);
        var manifest = new DevelopmentManifest(Environment.ProcessId, DateTime.UtcNow, "Example", "test", ["one"]);
        File.WriteAllBytes(Path.Combine(target.FullName, DevelopmentManifest.FileName), manifest.Serialize());
        string path = Path.Combine(target.FullName, "one");
        File.WriteAllText(path, "keep");
        Directory.CreateSymbolicLink(publisher.Folder, target.FullName);

        // Act
        publisher.Publish([new("one", [1])]);

        // Assert
        publisher.Failures.ShouldHaveSingleItem().Operation.ShouldBe("publish");
        DevelopmentDirectory.EnumerateFolders(_root.FullName).ShouldBeEmpty();
        DevelopmentDirectory.TryReadFile(publisher.Folder, "one", out _, out _).ShouldBeFalse();
        File.ReadAllText(path).ShouldBe("keep");
    }

    [Theory(DisplayName = "Cohesion Test [Hosting] - Cleanup: Never follow file or directory links or descend into a subfolder")]
    [InlineData(true)]
    [InlineData(false)]
    public void Cleanup_LinkInsideFolder_ShouldPreserveTargetAndNestedFiles(bool sweep)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var target = _root.CreateSubdirectory("target");
        string sentinel = Path.Combine(target.FullName, "sentinel");
        File.WriteAllText(sentinel, "keep");
        var publisher = new TestDevelopmentFilePublisher(_root.FullName);
        string folder = publisher.Folder;
        if (sweep)
        {
            folder = _root.CreateSubdirectory("2147483647-stale.test").FullName;
            Directory.CreateSymbolicLink(Path.Combine(_root.FullName, "2147483647-alias.test"), target.FullName);
            File.WriteAllText(Path.Combine(folder, "ordinary"), "");
        }
        else
        {
            publisher.Publish([new("ordinary", [1]), new("link", [2])]);
            File.Delete(Path.Combine(folder, "link"));
        }
        string link = Path.Combine(folder, "link");
        File.CreateSymbolicLink(link, sentinel);
        Directory.CreateSymbolicLink(Path.Combine(folder, "redirect"), target.FullName);
        string nested = Directory.CreateDirectory(Path.Combine(folder, "child")).FullName;
        File.WriteAllText(Path.Combine(nested, "keep"), "inside");

        // Act
        if (sweep) { publisher.Publish([new("one", [1])]); }
        publisher.Remove();

        // Assert
        File.ReadAllText(sentinel).ShouldBe("keep");
        File.ReadAllText(Path.Combine(nested, "keep")).ShouldBe("inside");
        new FileInfo(link).LinkTarget.ShouldBe(sentinel);
        File.Exists(Path.Combine(folder, "ordinary")).ShouldBeFalse();
        File.Exists(Path.Combine(folder, DevelopmentManifest.FileName)).ShouldBeFalse();
        publisher.Failures.ShouldHaveSingleItem().Operation.ShouldBe(sweep ? "sweep" : "remove");
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - Sweep: Should unlink a Unix socket left in a dead process's folder")]
    public void Sweep_UnixSocket_ShouldDeleteFolder()
    {
        // Arrange
        if (OperatingSystem.IsWindows() || !Socket.OSSupportsUnixDomainSockets) { return; }
        var folder = _root.CreateSubdirectory("2147483647-old.test");
        string path = Path.Combine(folder.FullName, "socket");
        if (Encoding.UTF8.GetByteCount(path) >= 104) { return; }
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        File.WriteAllText(Path.Combine(folder.FullName, "empty"), "");
        var other = _root.CreateSubdirectory("2147483647-other.test");
        var publisher = new TestDevelopmentFilePublisher(_root.FullName);

        // Act
        publisher.Publish([new("one", [1])]);

        // Assert
        Directory.Exists(folder.FullName).ShouldBeFalse();
        Directory.Exists(other.FullName).ShouldBeFalse();
        publisher.Failures.ShouldBeEmpty();
        publisher.Remove();
    }
}
