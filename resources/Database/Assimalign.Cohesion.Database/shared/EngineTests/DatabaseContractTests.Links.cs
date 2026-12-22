using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from RootNamespace because all five models run the same link tests.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    public static IEnumerable<object[]> CompleteLinks()
    {
        foreach (bool declared in new[] { false, true })
        {
            yield return ["directory", declared];
            foreach (string set in HasCatalog ? new[] { DataSet, "catalog" } : new[] { DataSet })
            {
                yield return [set + ".log", declared];
                yield return [set + ".bak", declared];
            }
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
            if (HasCatalog) { yield return ["catalog.dat", declared, false]; }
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
