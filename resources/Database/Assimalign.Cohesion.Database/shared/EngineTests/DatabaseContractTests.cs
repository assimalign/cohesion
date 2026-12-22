using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

// Deviates from RootNamespace because each model supplies the builder, file set and protocol family.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static bool HasCatalog => DataSet is "sql" or "keyvalue";

    [Fact(DisplayName = "Cohesion Test [Database] - A default database name receives the same refusal as an empty string")]
    public async Task DatabaseOperations_DefaultName_ShouldReportEmptyName()
    {
        // Arrange
        await using var engine = await CreateBuilder().BuildAsync(CancellationToken.None);
        string message = $"{DatabaseNameCases.Rule} The name is empty.";

        // Act / Assert
        Should.Throw<ArgumentException>(() => engine.HasFailingWorker(default)).Message.ShouldStartWith(message, Case.Sensitive);
        Should.Throw<ArgumentException>(() => engine.GetOfflineError(default)).Message.ShouldStartWith(message, Case.Sensitive);
        Should.Throw<ArgumentException>(() => engine.TryGetDatabase(default, out _)).Message.ShouldStartWith(message, Case.Sensitive);
        (await Should.ThrowAsync<ArgumentException>(() => engine.CreateDatabaseAsync(default, CancellationToken.None).AsTask())).Message.ShouldStartWith(message, Case.Sensitive);
        (await Should.ThrowAsync<ArgumentException>(() => engine.OpenDatabaseAsync(default, CancellationToken.None).AsTask())).Message.ShouldStartWith(message, Case.Sensitive);
        (await Should.ThrowAsync<ArgumentException>(() => engine.DropDatabaseAsync(default, CancellationToken.None).AsTask())).Message.ShouldStartWith(message, Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Create, open and drop agree with the SDK on database names")]
    [MemberData(nameof(DatabaseNameCases.Names), MemberType = typeof(DatabaseNameCases))]
    public async Task DatabaseOperations_NameTable_ShouldMatchExtractor(string name, string? reason)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = await CreateBuilder().BuildAsync(token);

        // Act / Assert
        if (reason is null)
        {
            var database = await engine.CreateDatabaseAsync(name, token);
            (await engine.OpenDatabaseAsync(name, token)).ShouldBeSameAs(database);
            await engine.DropDatabaseAsync(name, token);
            return;
        }

        string message = $"{DatabaseNameCases.Rule} {reason}";
        (await Should.ThrowAsync<ArgumentException>(() => engine.CreateDatabaseAsync(name, token).AsTask())).Message.ShouldStartWith(message, Case.Sensitive);
        (await Should.ThrowAsync<ArgumentException>(() => engine.OpenDatabaseAsync(name, token).AsTask())).Message.ShouldStartWith(message, Case.Sensitive);
        (await Should.ThrowAsync<ArgumentException>(() => engine.DropDatabaseAsync(name, token).AsTask())).Message.ShouldStartWith(message, Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Engine declarations validate the database at AddDatabase")]
    [MemberData(nameof(DatabaseNameCases.Names), MemberType = typeof(DatabaseNameCases))]
    public void AddDatabase_NameTable_ShouldMatchExtractor(string name, string? reason)
    {
        // Arrange
        var builder = CreateBuilder();

        // Act
        var failure = Record.Exception(() => builder.AddDatabase(name));

        // Assert
        if (reason is null) { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<ArgumentException>().Message.ShouldStartWith($"{DatabaseNameCases.Rule} {reason}", Case.Sensitive); }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Raw startup frames receive the database name refusal before authentication")]
    [MemberData(nameof(DatabaseNameCases.Names), MemberType = typeof(DatabaseNameCases))]
    public async Task Handshake_NameTable_ShouldMatchExtractor(string name, string? reason)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        var builder = CreateBuilder().AddServer(options => options.Listener = listener);
        if (reason is null) { builder.AddDatabase(name); }
        await using var engine = await builder.BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);
        await using var connection = await listener.CreateFactory().ConnectAsync(listener.EndPoint, token);
        await using var channel = new ProtocolChannel(connection.AsStream(), Family, leaveOpen: true);

        // Act
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, name, "tester");
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup, startup.Encode()), token);
        await channel.Writer.FlushAsync(token);
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();

        // Assert
        if (reason is null) { frame.Type.ShouldBe(ProtocolMessageType.Authenticate); }
        else
        {
            frame.Type.ShouldBe(ProtocolMessageType.Error);
            var error = ProtocolErrorMessage.Decode(frame.Payload.Span);
            error.Code.ShouldBe(ProtocolErrorCode.DatabaseNotFound);
            error.Message.ShouldBe($"{DatabaseNameCases.Rule} {reason}");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Unavailability takes precedence over an invalid startup database")]
    public async Task Handshake_DisposedEngine_ShouldRefuseBeforeNameCheck()
    {
        // Arrange. A separately hosted server can outlive the engine it serves.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder().BuildAsync(token);
        await using var server = CreateServer(engine, listener);
        await server.StartAsync(token);
        await using var connection = await listener.CreateFactory().ConnectAsync(listener.EndPoint, token);
        await using var channel = new ProtocolChannel(connection.AsStream(), Family, leaveOpen: true);
        while (server.Sessions.Count == 0) { await Task.Delay(10, token); }
        await engine.DisposeAsync();

        // Act
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, "bad name", "tester");
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup, startup.Encode()), token);
        await channel.Writer.FlushAsync(token);
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();

        // Assert
        frame.Type.ShouldBe(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(frame.Payload.Span).Code.ShouldBe(ProtocolErrorCode.Unavailable);
    }

    public static IEnumerable<object[]> Interruptions()
    {
        foreach (string operation in new[] { "open", "create", "declare" })
        {
            yield return [operation, "directory"];
            yield return [operation, "data-only"];
            yield return [operation, "sidecars-only"];
            yield return [operation, "foreign"];
            yield return [operation, "no-journal"];
            yield return [operation, "no-backup"];
            yield return [operation, "header"];
            yield return [operation, "initial-header"];
            yield return [operation, "initial-sidecars"];
            yield return [operation, "empty-sidecars"];
            yield return [operation, "orphan-journal"];
            yield return [operation, "orphan-backup"];
            if (DataSet == "sql")
            {
                yield return [operation, "claimed-header"];
                yield return [operation, "claimed-sets"];
                yield return [operation, "claimed-checkpoint"];
            }
            if (HasCatalog)
            {
                yield return [operation, "catalog-data-only"];
                yield return [operation, "catalog-sidecars-only"];
                yield return [operation, "catalog-no-journal"];
                yield return [operation, "catalog-no-backup"];
                yield return [operation, "catalog-header"];
                yield return [operation, "no-catalog-set"];
                yield return [operation, "no-data-set"];
                yield return [operation, "header-only"];
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Interrupted file sets receive a coded remedy without losing potential commits")]
    [MemberData(nameof(Interruptions))]
    public async Task Provision_InterruptedFileSet_ShouldReportRemedyOrComplete(string operation, string state)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            Interrupt(directory, state);
            var before = Snapshot(directory);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            if (operation == "declare") { builder.AddDatabase("Sales"); }

            // Act
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var engine = await builder.BuildAsync(CancellationToken.None);
                if (operation == "open") { await engine.OpenDatabaseAsync("Sales", CancellationToken.None); }
                if (operation == "create") { await engine.CreateDatabaseAsync("Sales", CancellationToken.None); }
                engine.TryGetDatabase("sales", out _).ShouldBeTrue();
            });

            // Assert
            if (operation == "declare" && Restartable(state))
            {
                failure.ShouldBeNull();
                var restart = CreateBuilder();
                restart.Options.RootPath = root;
                await using var reopened = await restart.BuildAsync(CancellationToken.None);
                (await reopened.OpenDatabaseAsync("sales", CancellationToken.None)).Name.ToString().ShouldBe("Sales");
                return;
            }
            AssertRemedy(failure.ShouldBeAssignableTo<DatabaseException>(), state);
            AssertSnapshot(directory, before);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static bool Restartable(string state)
        => state is "directory" or "initial-header" or "initial-sidecars" or "empty-sidecars" or "claimed-header" or "claimed-sets";

    private static void AssertRemedy(DatabaseException refusal, string state)
    {
        bool absent = state is "directory" or "empty-sidecars" or "orphan-backup" or "orphan-journal"
            or "sidecars-only" or "no-data-set" or "foreign";
        bool catalog = state is "catalog-sidecars-only" or "catalog-header" or "no-catalog-set";
        string code = DataSet switch
        {
            "graph" => "CG06018",
            "document" => "CD06103",
            "blob" => "CB06004",
            _ when absent => "CK06004",
            "sql" => "CS03401",
            "keyvalue" when catalog || Restartable(state) => "CV06106",
            "keyvalue" => "CV06104",
            _ => throw new InvalidOperationException()
        };
        var diagnostic = refusal.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe(code);
        refusal.Message.ShouldContain("Sales", Case.Sensitive);
        if (Restartable(state))
        {
            refusal.Message.ShouldContain(DataSet == "sql" || HasCatalog && absent
                ? "DropDatabaseAsync, then CreateDatabaseAsync" : "DropDatabaseAsync, then call CreateDatabaseAsync again", Case.Sensitive);
        }
        else if (absent)
        {
            refusal.Message.ShouldContain("If the database was being dropped, finish with DropDatabaseAsync, or otherwise preserve the files and restore the complete set from backup.", Case.Sensitive);
        }
        else
        {
            refusal.Message.ShouldNotContain("DropDatabaseAsync", Case.Sensitive);
            string remedy = (DataSet, state) switch
            {
                ("keyvalue", _) when catalog => "Preserve all storage and restore the complete database from backup",
                ("sql", "no-catalog-set") => "Preserve all files and restore the complete database from backup",
                ("sql", "header" or "header-only" or "catalog-header" or "catalog-sidecars-only" or "claimed-checkpoint" or "nonempty") => "Preserve all files for investigation",
                _ => "Preserve all files and restore the complete file set from backup",
            };
            refusal.Message.ShouldContain(remedy, Case.Sensitive);
        }
    }

    public static IEnumerable<object[]> RemainingFiles()
    {
        // Every subset includes every prefix of both the old and new delete orders,
        // including the point where only sidecars or the creation claim survive.
        string[] files = StorageFiles().ToArray();
        for (int mask = 0; mask < (1 << files.Length); mask++)
        {
            yield return [string.Join(',', files.Where((_, index) => (mask & (1 << index)) != 0))];
        }
    }

    private static IEnumerable<string> StorageFiles()
    {
        foreach (string set in HasCatalog ? new[] { DataSet, "catalog" } : new[] { DataSet })
        {
            yield return set + ".dat";
            yield return set + ".log";
            yield return set + ".bak";
        }
        if (DataSet == "sql") { yield return "sql.create"; }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A declaration can restart after any subset of the empty files was removed")]
    [MemberData(nameof(RemainingFiles))]
    public async Task BuildAsync_InterruptedRestart_ShouldComplete(string remaining)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, "sales")).FullName;
            foreach (string file in remaining.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string path = Path.Combine(directory, file);
                if (file == "sql.create") { File.WriteAllText(path, "COHSQLCREATE1\n"); }
                else { File.WriteAllBytes(path, file.EndsWith(".dat", StringComparison.Ordinal) ? new byte[Page.Size] : []); }
            }
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            builder.AddDatabase("Sales");

            // Act
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Assert
            engine.TryGetDatabase("sales", out _).ShouldBeTrue();
            Directory.GetFiles(directory).Select(Path.GetFileName).ShouldBe(StorageFiles().Where(file => file != "sql.create"), ignoreOrder: true);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Declared creation retries empty files but preserves nonempty sidecars")]
    [InlineData("dat", true)]
    [InlineData("log", true)]
    [InlineData("bak", true)]
    [InlineData("log", false)]
    [InlineData("bak", false)]
    public async Task BuildAsync_UnfinishedCreation_ShouldOnlyRestartEmptyFiles(string last, bool empty)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            Interrupt(directory, "directory");
            foreach (string extension in new[] { "dat", "log", "bak" })
            {
                File.WriteAllBytes(Path.Combine(directory, DataSet + "." + extension), extension == last && !empty ? [42] : []);
                if (extension == last) { break; }
            }
            var before = Snapshot(directory);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            builder.AddDatabase("Sales");

            // Act
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var engine = await builder.BuildAsync(CancellationToken.None);
                engine.TryGetDatabase("sales", out _).ShouldBeTrue();
            });

            // Assert
            if (empty) { failure.ShouldBeNull(); }
            else
            {
                AssertRemedy(failure.ShouldBeAssignableTo<DatabaseException>(), "nonempty");
                AssertSnapshot(directory, before);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> CreateFilesAsync(string root)
    {
        var builder = CreateBuilder();
        builder.Options.RootPath = root;
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await engine.CreateDatabaseAsync("Sales", CancellationToken.None);
        return Path.Combine(root, "sales");
    }

    private static void Interrupt(string directory, string state)
    {
        string set = state.StartsWith("catalog-", StringComparison.Ordinal) ? "catalog" : DataSet;
        string path = Path.Combine(directory, set);
        switch (state)
        {
            case "directory":
            case "no-data-set":
            case "no-catalog-set":
                string pattern = state == "directory" ? "*" : state == "no-data-set" ? DataSet + ".*" : "catalog.*";
                foreach (var file in Directory.GetFiles(directory, pattern)) { File.Delete(file); }
                break;
            case "sidecars-only":
            case "catalog-sidecars-only":
                File.Delete(path + ".dat");
                break;
            case "foreign":
                Interrupt(directory, "directory");
                File.WriteAllText(Path.Combine(directory, "keep.txt"), "unrelated");
                break;
            case "empty-sidecars":
            case "orphan-journal":
            case "orphan-backup":
                Interrupt(directory, "directory");
                File.WriteAllBytes(path + ".log", state == "orphan-journal" ? [1] : []);
                File.WriteAllBytes(path + ".bak", state == "orphan-backup" ? [2] : []);
                break;
            case "claimed-header":
            case "claimed-sets":
            case "claimed-checkpoint":
                Interrupt(directory, state == "claimed-checkpoint" ? "header" : "initial-sidecars");
                if (state == "claimed-sets")
                {
                    File.WriteAllBytes(Path.Combine(directory, "catalog.dat"), new byte[Page.Size]);
                    File.WriteAllBytes(Path.Combine(directory, "catalog.log"), []);
                    File.WriteAllBytes(Path.Combine(directory, "catalog.bak"), []);
                }
                File.WriteAllText(Path.Combine(directory, "sql.create"), "COHSQLCREATE1\n");
                break;
            case "initial-sidecars":
                Interrupt(directory, "initial-header");
                File.WriteAllBytes(path + ".log", []);
                File.WriteAllBytes(path + ".bak", []);
                break;
            case "initial-header":
                Interrupt(directory, "data-only");
                if (HasCatalog) { Interrupt(directory, "no-catalog-set"); }
                goto case "header";
            case "header-only":
                Interrupt(directory, "no-catalog-set");
                goto case "header";
            case "header":
            case "catalog-header":
                using (var data = File.OpenWrite(path + ".dat")) { data.SetLength(Page.Size); }
                break;
            case "data-only":
            case "catalog-data-only":
                File.Delete(path + ".log");
                File.Delete(path + ".bak");
                break;
            case "no-journal":
            case "catalog-no-journal":
                File.Delete(path + ".log");
                break;
            case "no-backup":
            case "catalog-no-backup":
                File.Delete(path + ".bak");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }
    }
}
