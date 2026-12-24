using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from RootNamespace because all five models run the same link tests.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    /// <summary>
    /// A loop in the path to an existing database makes inspection fail even for a privileged caller.
    /// </summary>
    /// <param name="operation">The operation attempted with an inaccessible database directory.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database] - A failed lookup through the root preserves every file and allows retry")]
    [InlineData("open")]
    [InlineData("create")]
    [InlineData("drop")]
    public async Task DatabaseFiles_LoopingRoot_ShouldRefuseInspection(string operation)
    {
        // Arrange
        string parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(parent, "root");
            string target = Directory.CreateDirectory(Path.Combine(parent, "target")).FullName;
            CreateDirectoryLink(root, target);
            await CreateFilesAsync(root);
            string directory = Path.Combine(target, "sales");
            var before = Snapshot(directory);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            Directory.Delete(root);
            CreateDirectoryLink(root, root);

            // Act
            DatabaseException failure;
            try
            {
                failure = await Should.ThrowAsync<DatabaseException>(async () =>
                {
                    switch (operation)
                    {
                        case "open": await engine.OpenDatabaseAsync("sales", CancellationToken.None); break;
                        case "create": await engine.CreateDatabaseAsync("sales", CancellationToken.None); break;
                        case "drop": await engine.DropDatabaseAsync("sales", CancellationToken.None); break;
                    }
                });
            }
            finally
            {
                // On Unix an unresolvable directory link is still a file-system entry.
                if (System.OperatingSystem.IsWindows()) { Directory.Delete(root); }
                else { File.Delete(root); }
                CreateDirectoryLink(root, target);
            }

            // Assert
            AssertInspectionRefused(failure);
            AssertSnapshot(directory, before);
            var database = await engine.OpenDatabaseAsync("sales", CancellationToken.None);
            database.Name.ToString().ShouldBe("Sales");
            await engine.DropDatabaseAsync("sales", CancellationToken.None);
            Directory.GetFileSystemEntries(target).ShouldNotContain(directory);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    /// <summary>
    /// A loop at the database's own name prevents inspection even when the engine has it open.
    /// </summary>
    /// <param name="operation">The operation attempted while the database link loops.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database] - A looping database directory refuses inspection and preserves the target")]
    [InlineData("open")]
    [InlineData("create")]
    [InlineData("drop-closed")]
    [InlineData("drop-open")]
    [InlineData("list")]
    public async Task DatabaseFiles_LoopingDatabaseDirectory_ShouldPreserveTheTarget(string operation)
    {
        // Arrange
        string parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(parent, "root");
            var seed = CreateBuilder();
            seed.Options.RootPath = root;
            await using (var engine = await seed.BuildAsync(CancellationToken.None))
            {
                await WriteDataAsync(await engine.CreateDatabaseAsync("Sales", CancellationToken.None));
            }

            string directory = Path.Combine(root, "sales");
            string target = Path.Combine(parent, "target");
            Directory.Move(directory, target);
            CreateDirectoryLink(directory, target);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using (var engine = await builder.BuildAsync(CancellationToken.None))
            {
                if (operation == "drop-open") { await engine.OpenDatabaseAsync("sales", CancellationToken.None); }
                var before = Snapshot(target);
                Directory.Delete(directory);
                CreateDirectoryLink(directory, directory);
                try
                {
                    // Act
                    var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                    {
                        switch (operation)
                        {
                            case "open": await engine.OpenDatabaseAsync("sales", CancellationToken.None); break;
                            case "create": await engine.CreateDatabaseAsync("sales", CancellationToken.None); break;
                            case "drop-closed" or "drop-open": await engine.DropDatabaseAsync("sales", CancellationToken.None); break;
                            case "list":
                            {
                                await using var databases = engine.GetDatabasesAsync(CancellationToken.None).GetAsyncEnumerator();
                                await databases.MoveNextAsync();
                                break;
                            }
                        }
                    });

                    // Assert
                    AssertInspectionRefused(failure);
                    if (operation == "drop-open")
                    {
                        // Closing can checkpoint the database before the drop inspects the link.
                        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
                        Directory.GetFiles(target).ShouldBe(before.Keys, ignoreOrder: true);
                    }
                    else { AssertSnapshot(target, before); }
                }
                finally
                {
                    if (System.OperatingSystem.IsWindows()) { Directory.Delete(directory); }
                    else { File.Delete(directory); }
                    CreateDirectoryLink(directory, target);
                }
            }

            var retry = CreateBuilder();
            retry.Options.RootPath = root;
            await using var reopened = await retry.BuildAsync(CancellationToken.None);
            (await ReadDataAsync(await reopened.OpenDatabaseAsync("sales", CancellationToken.None))).ShouldBe(7);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    /// <summary>
    /// A file occupying a database name is protected from drop and has no database to list.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database] - Drop preserves an ordinary file and listing skips entries without a data file")]
    public async Task DropDatabaseAsync_OrdinaryFile_ShouldRefuseAndSkipOnListing()
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            string file = Path.Combine(root, "sales");
            File.WriteAllText(file, "preserve");
            Directory.CreateDirectory(Path.Combine(root, "empty"));

            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(() => engine.DropDatabaseAsync("sales", CancellationToken.None).AsTask());

            // Assert
            AssertInspectionRefused(failure);
            await AssertOnlyOtherDatabaseListedAsync(engine);
            File.ReadAllText(file).ShouldBe("preserve");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// A link without a database directory is protected from drop and has no data file to list.
    /// </summary>
    /// <param name="missing">Use an absent directory target or an ordinary file target.</param>
    /// <returns>The asynchronous test.</returns>
    [LinkTheory(DisplayName = "Cohesion Test [Database] - Listing skips a dangling database link and a link to a file")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetDatabasesAsync_LinkWithoutDatabaseDirectory_ShouldSkipTheEntry(bool missing)
    {
        // Arrange
        string parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(parent, "root");
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            string link = Path.Combine(root, "sales");
            string target = Path.Combine(parent, "target");
            if (!missing) { File.WriteAllText(target, "preserve"); }
            var entry = missing ? Directory.CreateSymbolicLink(link, target) : File.CreateSymbolicLink(link, target);

            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(() => engine.DropDatabaseAsync("sales", CancellationToken.None).AsTask());

            // Assert
            AssertInspectionRefused(failure);
            await AssertOnlyOtherDatabaseListedAsync(engine);
            entry.Refresh();
            entry.LinkTarget.ShouldBe(target);
            if (!missing) { File.ReadAllText(target).ShouldBe("preserve"); }
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    private static async Task AssertOnlyOtherDatabaseListedAsync(DatabaseEngine engine)
    {
        // A closed database must be discovered on disk to appear in the listing.
        var other = await engine.CreateDatabaseAsync("Other", CancellationToken.None);
        await other.DisposeAsync();
        await using var databases = engine.GetDatabasesAsync(CancellationToken.None).GetAsyncEnumerator();
        (await databases.MoveNextAsync()).ShouldBeTrue();
        databases.Current.Name.ToString().ShouldBe("Other");
        (await databases.MoveNextAsync()).ShouldBeFalse();
    }

    public static IEnumerable<object[]> CompleteLinks()
    {
        foreach (bool declared in new[] { false, true })
        {
            yield return ["directory", declared];
            yield return [DataSet + ".log", declared];
            yield return [DataSet + ".bak", declared];
        }
    }

    [LinkTheory(DisplayName = "Cohesion Test [Database] - Complete databases open through links and protect the targets from competing declarations and drop")]
    [MemberData(nameof(CompleteLinks))]
    public async Task Open_LinkedDirectoryOrSidecar_ShouldCheckTheTarget(string entry, bool declared)
    {
        // Arrange
        string parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(parent, "root");
            string directory = await CreateFilesAsync(root);
            string target = Path.Combine(parent, "target");
            var link = MoveToTarget(directory, entry, target);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            if (declared) { builder.AddDatabase("sales"); }

            // Act
            await using (var engine = await builder.BuildAsync(CancellationToken.None))
            {
                engine.TryGetDatabase("sales", out _).ShouldBe(declared);
                var database = await engine.OpenDatabaseAsync("sales", CancellationToken.None);
                database.Name.ToString().ShouldBe("Sales");
                await AssertCompetingDeclarationAsync(root, directory);
            }

            // Assert. Hold only the target so that no other file can account for the conflict.
            string held = entry == "directory" ? Path.Combine(target, DataSet + ".dat") : target;
            using (var writer = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                await AssertCompetingDeclarationAsync(root, directory);
            }
            await AssertDropRefusedAsync(root, directory, link, target);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    public static IEnumerable<object[]> RefusedLinks()
    {
        foreach (bool declared in new[] { false, true })
        {
            yield return [DataSet + ".dat", declared, false];
        }
        foreach (string entry in new[] { "directory", DataSet + ".dat", DataSet + ".log", DataSet + ".bak", "unrelated" })
        {
            yield return [entry, true, true];
        }
    }

    [LinkTheory(DisplayName = "Cohesion Test [Database] - A linked data file or a link in an interrupted creation prevents inspection and deletion")]
    [MemberData(nameof(RefusedLinks))]
    public async Task Open_UnsafeLink_ShouldPreserveEveryFile(string entry, bool declared, bool interrupted)
    {
        // Arrange
        string parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(parent, "root");
            string directory = await CreateFilesAsync(root);
            if (interrupted) { Interrupt(directory, "initial-sidecars"); }
            if (entry == "unrelated") { File.WriteAllBytes(Path.Combine(directory, entry), [1]); }
            string target = Path.Combine(parent, "target");
            var link = MoveToTarget(directory, entry, target);
            var before = Snapshot(directory);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            if (declared) { builder.AddDatabase("sales"); }

            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            {
                await using var engine = await builder.BuildAsync(CancellationToken.None);
                if (!declared) { await engine.OpenDatabaseAsync("sales", CancellationToken.None); }
            });

            // Assert
            AssertInspectionRefused(failure);
            AssertSnapshot(directory, before);
            await AssertDropRefusedAsync(root, directory, link, target);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); }
        catch (IOException error) when (LinkTheoryAttribute.LacksLinkPrivilege(error))
        {
            using var process = Process.Start("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")!;
            process.WaitForExit();
            process.ExitCode.ShouldBe(0);
        }
    }

    private static FileSystemInfo MoveToTarget(string directory, string entry, string target)
    {
        if (entry == "directory")
        {
            Directory.Move(directory, target);
            return Directory.CreateSymbolicLink(directory, target);
        }
        string file = Path.Combine(directory, entry);
        File.Move(file, target);
        return File.CreateSymbolicLink(file, target);
    }

    private static async Task AssertCompetingDeclarationAsync(string root, string directory)
    {
        var before = Snapshot(directory);
        var other = CreateBuilder();
        other.Options.RootPath = root;
        other.AddDatabase("sales");
        AssertBusy(await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await using var unexpected = await other.BuildAsync(CancellationToken.None);
        }));
        AssertSnapshot(directory, before);
    }

    private static async Task AssertDropRefusedAsync(string root, string directory, FileSystemInfo link, string target)
    {
        var dropper = CreateBuilder();
        dropper.Options.RootPath = root;
        await using var engine = await dropper.BuildAsync(CancellationToken.None);
        var before = Snapshot(directory);
        AssertInspectionRefused(await Should.ThrowAsync<DatabaseException>(() => engine.DropDatabaseAsync("sales", CancellationToken.None).AsTask()));
        link.Refresh();
        link.LinkTarget.ShouldBe(target);
        // Snapshot reads through the link, including every target file for a linked directory.
        AssertSnapshot(directory, before);
    }

    private static void AssertInspectionRefused(DatabaseException failure)
    {
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06004");
        failure.Message.ShouldBe("Database 'sales' cannot be inspected or cleared safely. Preserve the files, check directory permissions, links and exclusive access, then retry.");
    }
}
