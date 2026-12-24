using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

// Deviates from RootNamespace because each model supplies the builder, file set and protocol family.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private readonly ITestOutputHelper _output;

    public DatabaseContractTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A relative root stays under the directory prepared at build (#2275)")]
    public async Task CreateDatabaseAsync_CurrentDirectoryChanged_ShouldUseOriginalRoot()
    {
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, CreateDatabaseAsync_CurrentDirectoryChanged_ShouldUseOriginalRoot);
            return;
        }

        // Arrange
        string original = Directory.GetCurrentDirectory();
        string first = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string second = Directory.CreateDirectory(Path.Combine(first, "second")).FullName;
            Directory.SetCurrentDirectory(first);
            var builder = CreateBuilder();
            builder.Options.RootPath = "store";
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Act
            Directory.SetCurrentDirectory(second);
            await engine.CreateDatabaseAsync("sales", CancellationToken.None);

            // Assert
            File.Exists(Path.Combine(first, "store", "sales", DataSet + ".dat")).ShouldBeTrue();
            Directory.Exists(Path.Combine(second, "store")).ShouldBeFalse();
            builder.Options.RootPath.ToString().ShouldBe("store");
        }
        finally
        {
            Directory.SetCurrentDirectory(original);
            Directory.Delete(first, recursive: true);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - An undeclared engine can finish a drop before the declaration starts (#2275)")]
    public async Task BuildAsync_OrphanJournal_ShouldAllowDropThenDeclaredStart()
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            Interrupt(directory, "orphan-journal");
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            builder.AddDatabase("Sales");

            // Act
            var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
            {
                await using var unexpected = await builder.BuildAsync(CancellationToken.None);
            });
            var cleanup = CreateBuilder();
            cleanup.Options.RootPath = root;
            await using (var engine = await cleanup.BuildAsync(CancellationToken.None))
            {
                await engine.DropDatabaseAsync("Sales", CancellationToken.None);
            }
            var retry = CreateBuilder();
            retry.Options.RootPath = root;
            retry.AddDatabase("Sales");
            await using var started = await retry.BuildAsync(CancellationToken.None);

            // Assert
            AssertRemedy(refusal, "orphan-journal");
            started.TryGetDatabase("Sales", out _).ShouldBeTrue();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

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
            yield return [operation, "first-slot-only"];
            yield return [operation, "second-slot-only"];
            foreach (string cut in new[] { "zero-pages", "page-one", "torn-slot", "partial-page" })
            {
                yield return [operation, cut];
                yield return [operation, cut + "-sidecars"];
            }
            yield return [operation, "foreign-beside-primary"];
            yield return [operation, "identity-no-slots"];
            yield return [operation, "record"];
            yield return [operation, "journal"];
            yield return [operation, "backup"];
            yield return [operation, "record-missing-journal"];
            yield return [operation, "journal-missing-backup"];
            yield return [operation, "empty-sidecars"];
            yield return [operation, "orphan-journal"];
            yield return [operation, "orphan-backup"];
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
            string directory = await CreateFilesAsync(root, capturePageOne: state is "page-one" or "page-one-sidecars");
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
            var refusal = failure.ShouldBeAssignableTo<DatabaseException>();
            if (operation == "create" && state is "record" or "journal" or "backup" or "identity-no-slots")
            {
                var diagnostic = refusal.Diagnostics.ShouldHaveSingleItem();
                diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
                diagnostic.Code.ShouldBe("CK03001");
            }
            else if (state is "record" or "journal" or "backup")
            {
                var diagnostic = refusal.Diagnostics.ShouldHaveSingleItem();
                diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
                refusal.Message.ShouldContain("header magic number mismatch, and no header slot verifies", Case.Sensitive);
            }
            else if (state == "identity-no-slots")
            {
                StorageCorruptionException.Find(refusal).ShouldNotBeNull().PageId.ShouldBe((PageId)0L);
                refusal.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CK06003");
            }
            else { AssertRemedy(refusal, state); }
            AssertSnapshot(directory, before);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static bool Restartable(string state)
        => state is "directory" or "empty-sidecars" or "zero-pages" or "zero-pages-sidecars"
            or "page-one" or "page-one-sidecars" or "torn-slot" or "torn-slot-sidecars"
            or "partial-page" or "partial-page-sidecars";

    private static void AssertRemedy(DatabaseException refusal, string state)
    {
        bool absent = state is "directory" or "empty-sidecars" or "orphan-backup" or "orphan-journal"
            or "sidecars-only" or "foreign";
        string code = CreationRefusalCode(absent, Restartable(state));
        var diagnostic = refusal.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe(code);
        refusal.Message.ShouldContain("Sales", Case.Sensitive);
        if (Restartable(state))
        {
            refusal.Message.ShouldBe("Creation of database 'Sales' did not finish. Declare it on the engine builder with AddDatabase " +
                "so the engine finishes creation at startup, or call DropDatabaseAsync and then CreateDatabaseAsync to start again.");
        }
        else if (absent)
        {
            refusal.Message.ShouldBe("Database 'Sales' has files without a data file. If the database was being dropped, " +
                "finish with DropDatabaseAsync on an engine that does not declare the database. Otherwise preserve " +
                "the files and restore the complete set from backup.");
        }
        else
        {
            refusal.Message.ShouldNotContain("DropDatabaseAsync", Case.Sensitive);
            refusal.Message.ShouldContain("Preserve all files and restore the complete file set from backup", Case.Sensitive);
        }
    }

    public static IEnumerable<object[]> RemainingFiles()
    {
        // Include every interruption of deletion, even when only a sidecar survives.
        string[] files = StorageFiles().ToArray();
        for (int mask = 0; mask < (1 << files.Length); mask++)
        {
            yield return [string.Join(',', files.Where((_, index) => (mask & (1 << index)) != 0))];
        }
    }

    private static IEnumerable<string> StorageFiles()
    {
        yield return DataSet + ".dat";
        yield return DataSet + ".log";
        yield return DataSet + ".bak";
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
                File.WriteAllBytes(path, file.EndsWith(".dat", StringComparison.Ordinal) ? new byte[Page.Size] : []);
            }
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            builder.AddDatabase("Sales");

            // Act
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Assert
            engine.TryGetDatabase("sales", out _).ShouldBeTrue();
            Directory.GetFiles(directory).Select(Path.GetFileName).ShouldBe(StorageFiles(), ignoreOrder: true);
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

    private static async Task<string> CreateFilesAsync(string root, bool capturePageOne = false)
    {
        var builder = CreateBuilder();
        builder.Options.RootPath = root;
        string directory = Path.Combine(root, "sales");
        var capture = capturePageOne ? new CreatePause(directory, "capture", CancellationToken.None) : null;
        if (capture is not null) { builder.Options.StorageStrategy = new PausedStrategy(capture); }
        await using (var engine = await builder.BuildAsync(CancellationToken.None))
        {
            await engine.CreateDatabaseAsync("Sales", CancellationToken.None);
        }
        if (capture is not null)
        {
            File.WriteAllBytes(Path.Combine(directory, DataSet + ".dat"), capture.InitialPages.ShouldNotBeNull());
        }
        return directory;
    }

    private static void WriteStoppedCreation(string directory, string path, string state)
    {
        byte[] bytes = new byte[state.StartsWith("partial-page", StringComparison.Ordinal) ? 2 * Page.Size - 1 : 2 * Page.Size];
        if (state is "page-one" or "page-one-sidecars")
        {
            bytes = File.ReadAllBytes(path + ".dat");
            bytes.Length.ShouldBe(2 * Page.Size);
            bytes.AsSpan(0, Page.Size).ContainsAnyExcept((byte)0).ShouldBeFalse();
            bytes.AsSpan(Page.Size, Page.HeaderSize).ContainsAnyExcept((byte)0).ShouldBeTrue();
            bytes.AsSpan(Page.Size + Page.HeaderSize).ContainsAnyExcept((byte)0).ShouldBeFalse();
        }
        if (state is "torn-slot" or "torn-slot-sidecars")
        {
            // Keep the magic and fields at the start of a real slot but cut the write through its identity.
            int cut = StorageHeaderSlotFormat.Slot0Offset + StorageHeaderSlotFormat.IdentityOffset;
            File.ReadAllBytes(path + ".dat").AsSpan(0, cut).CopyTo(bytes);
            StorageHeaderSlotFormat.TryReadSlot(bytes, 0, out _).ShouldBeFalse();
        }
        if (state == "foreign-beside-primary") { File.WriteAllText(Path.Combine(directory, "keep.txt"), "unrelated"); }
        if (state == "record") { bytes[Page.Size + Page.HeaderSize] = 1; }
        if (state == "record-missing-journal") { bytes[^1] = 1; }
        File.WriteAllBytes(path + ".dat", bytes);
        if (state is "zero-pages" or "page-one" or "torn-slot" or "partial-page") { Interrupt(directory, "data-only"); return; }

        File.WriteAllBytes(path + ".log", state is "journal" or "journal-missing-backup" ? [1] : []);
        File.WriteAllBytes(path + ".bak", state == "backup" ? [2] : []);
        if (state == "journal-missing-backup") { File.Delete(path + ".bak"); }
        if (state == "record-missing-journal") { File.Delete(path + ".log"); }
    }

    private static void Interrupt(string directory, string state)
    {
        string path = Path.Combine(directory, DataSet);
        switch (state)
        {
            case "directory":
                foreach (var file in Directory.GetFiles(directory)) { File.Delete(file); }
                break;
            case "sidecars-only":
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
            case "identity-no-slots":
                byte[] occupied = new byte[2 * Page.Size];
                File.ReadAllBytes(path + ".dat").AsSpan(0, StorageHeaderSlotFormat.Slot0Offset).CopyTo(occupied);
                occupied[^1] = 1;
                File.WriteAllBytes(path + ".dat", occupied);
                File.WriteAllBytes(path + ".log", []);
                File.WriteAllBytes(path + ".bak", []);
                break;
            case "first-slot-only":
            case "second-slot-only":
                Interrupt(directory, "initial-sidecars");
                byte[] header = File.ReadAllBytes(path + ".dat");
                const int offset = StorageHeaderSlotFormat.Slot0Offset;
                const int size = StorageHeaderSlotFormat.SlotSize;
                StorageHeaderSlotFormat.TryReadSlot(header, 0, out _).ShouldBeTrue();
                if (state == "first-slot-only") { Array.Resize(ref header, offset + size); }
                else
                {
                    header.AsSpan(offset, size).CopyTo(header.AsSpan(StorageHeaderSlotFormat.Slot1Offset));
                    header.AsSpan(offset, size).Clear();
                    StorageHeaderSlotFormat.TryReadSlot(header, 1, out _).ShouldBeTrue();
                }
                File.WriteAllBytes(path + ".dat", header);
                break;
            case "zero-pages":
            case "zero-pages-sidecars":
            case "partial-page":
            case "partial-page-sidecars":
            case "page-one":
            case "page-one-sidecars":
            case "torn-slot":
            case "torn-slot-sidecars":
            case "foreign-beside-primary":
            case "record":
            case "journal":
            case "backup":
            case "record-missing-journal":
            case "journal-missing-backup":
                WriteStoppedCreation(directory, path, state);
                break;
            case "initial-sidecars":
                Interrupt(directory, "initial-header");
                File.WriteAllBytes(path + ".log", []);
                File.WriteAllBytes(path + ".bak", []);
                break;
            case "initial-header":
                Interrupt(directory, "data-only");
                goto case "header";
            case "header":
                using (var data = File.OpenWrite(path + ".dat")) { data.SetLength(Page.Size); }
                break;
            case "data-only":
                File.Delete(path + ".log");
                File.Delete(path + ".bak");
                break;
            case "no-journal":
                File.Delete(path + ".log");
                break;
            case "no-backup":
                File.Delete(path + ".bak");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }
    }
}
