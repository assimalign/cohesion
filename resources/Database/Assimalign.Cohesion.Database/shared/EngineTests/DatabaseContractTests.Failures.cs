using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

// Deviates from RootNamespace because each model supplies its own storage strategy.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    /// <summary>
    /// Exercises both entry points with file, storage and index failures and with unrelated exceptions.
    /// </summary>
    public static IEnumerable<object[]> EntryFailures()
    {
        foreach (bool create in new[] { false, true })
        {
            yield return [create, "io"];
            yield return [create, "denied"];
            yield return [create, "storage"];
            yield return [create, "offline"];
            yield return [create, "written"];
            yield return [create, "initial-commit"];
            yield return [create, "index"];
            yield return [create, "wrapped-index"];
            yield return [create, "aggregate-storage"];
            yield return [create, "coded-storage"];
            yield return [create, "invalid"];
            yield return [create, "canceled"];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Create and open code storage failures and preserve other exceptions")]
    [MemberData(nameof(EntryFailures))]
    public async Task CreateOrOpen_StrategyThrows_ShouldReportTheOperationAsync(bool create, string kind)
    {
        // Arrange
        Exception cause = kind switch
        {
            "io" => new IOException("File failed."),
            "denied" => new UnauthorizedAccessException("File denied."),
            "storage" => new StorageIOException("Storage failed."),
            "offline" or "written" => await OfflineFailureAsync(kind == "written"),
            "initial-commit" => DatabaseTransactionCommitUnconfirmedException.Create(offlineCode, "Sales", await OfflineFailureAsync(true)),
            "index" => new IndexException("Index failed."),
            "wrapped-index" => new InvalidOperationException("Index setup failed.", new IndexException("Index failed.")),
            "aggregate-storage" => new AggregateException(new InvalidOperationException(), new StorageTransactionException("Bracket failed.")),
            "coded-storage" => new DatabaseException("Storage wrapper.", [new Diagnostic
            { Code = storageCode, Message = "Storage wrapper.", Severity = DiagnosticSeverity.Error }], new StorageIOException("Failed.")),
            "invalid" => new InvalidOperationException("Unexpected state."),
            "canceled" => new OperationCanceledException(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var builder = CreateBuilder();
        builder.Options.StorageStrategy = new FailingStrategy(cause, exists: !create);
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            if (create) { await engine.CreateDatabaseAsync("Sales", CancellationToken.None); }
            else { await engine.OpenDatabaseAsync("Sales", CancellationToken.None); }
        });

        // Assert
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        if (kind is "invalid" or "canceled")
        {
            error.ShouldBeSameAs(cause);
        }
        else if (!create && StorageOfflineException.Find(cause) is { } storageOffline)
        {
            var offline = error.ShouldBeOfType<DatabaseOfflineException>();
            offline.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(offlineCode);
            offline.InnerException.ShouldBeSameAs(storageOffline);
            offline.Message.ShouldContain("OpenDatabaseAsync", Case.Sensitive);
        }
        else
        {
            AssertStorageFailure(error.ShouldBeOfType<DatabaseException>(), create).ShouldBeSameAs(cause);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Statements report a denied file without requiring an inner I/O error")]
    public async Task TranslateFailure_DeniedFile_ShouldUseStorageCodeAsync()
    {
        // Arrange
        await using var engine = await CreateBuilder().BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("Sales", CancellationToken.None);
        var cause = new UnauthorizedAccessException("Denied.");

        // Act
        var error = database.TranslateFailure(cause).ShouldBeOfType<DatabaseException>();

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(storageCode);
        error.InnerException.ShouldBeSameAs(cause);
    }

    private static async Task<StorageOfflineException> OfflineFailureAsync(bool written, IOException? cause = null)
    {
        await using var engine = await CreateBuilder().BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("source", CancellationToken.None);
        database.DataStorage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, "Interrupted.", cause ?? new IOException()).ShouldBeTrue();
        var offline = database.DataStorage.OfflineError.ShouldNotBeNull();
        return written ? StorageOfflineException.CommitUnconfirmed(offline) : offline;
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Declared and enumerated databases report the failed operation")]
    [InlineData("create")]
    [InlineData("open")]
    [InlineData("enumerate")]
    public async Task Provision_DeniedFile_ShouldRetainTheStorageFailureAsync(string operation)
    {
        // Arrange
        var cause = new UnauthorizedAccessException("File denied.");
        var builder = CreateBuilder();
        builder.Options.StorageStrategy = new FailingStrategy(cause, exists: operation != "create");
        if (operation != "enumerate") { builder.AddDatabase("Sales"); }

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            if (operation == "enumerate")
            {
                await using var databases = engine.GetDatabasesAsync(CancellationToken.None).GetAsyncEnumerator();
                await databases.MoveNextAsync();
            }
        });

        // Assert
        AssertStorageFailure(error, create: operation == "create").ShouldBeSameAs(cause);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A blocked database directory gives a storage error and permits retry")]
    public async Task CreateDatabaseAsync_RootReplacedByFile_ShouldPermitRetryAsync()
    {
        // Arrange
        string parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(parent, "root");
            string saved = Path.Combine(parent, "saved");
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            Directory.Move(root, saved);
            File.WriteAllBytes(root, []);

            // Act
            var error = await Should.ThrowAsync<DatabaseException>(() => engine.CreateDatabaseAsync("Sales", CancellationToken.None).AsTask());

            // Assert
            AssertStorageFailure(error, create: true);
            engine.TryGetDatabase("Sales", out _).ShouldBeFalse();
            File.Delete(root);
            Directory.Move(saved, root);
            await engine.CreateDatabaseAsync("Sales", CancellationToken.None);
            engine.TryGetDatabase("Sales", out _).ShouldBeTrue();
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    [ReadOnlyFileFact(DisplayName = "Cohesion Test [Database] - A read-only data file gives a storage error and permits retry")]
    public async Task OpenDatabaseAsync_ReadOnlyDataFile_ShouldPermitRetryAsync()
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            var before = Snapshot(directory);
            var data = new FileInfo(Path.Combine(directory, DataSet + ".dat"));
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            data.IsReadOnly = true;

            // Act
            DatabaseException error;
            try
            {
                error = await Should.ThrowAsync<DatabaseException>(() => engine.OpenDatabaseAsync("Sales", CancellationToken.None).AsTask());
            }
            finally { data.IsReadOnly = false; }

            // Assert
            AssertStorageFailure(error, create: false);
            engine.TryGetDatabase("Sales", out _).ShouldBeFalse();
            AssertSnapshot(directory, before);
            await engine.OpenDatabaseAsync("Sales", CancellationToken.None);
            engine.TryGetDatabase("Sales", out _).ShouldBeTrue();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A failed create leaves a recognizable file set that can be dropped and created again")]
    public async Task CreateDatabaseAsync_FirstSyncFails_ShouldGiveAWorkingRemedyAsync()
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = Path.Combine(root, "sales");
            var pause = new CreatePause(directory, "sync", CancellationToken.None) { FailSync = 1 };
            var first = CreateBuilder();
            first.Options.StorageStrategy = new PausedStrategy(pause);
            await using (var engine = await first.BuildAsync(CancellationToken.None))
            {
                var error = await Should.ThrowAsync<DatabaseException>(() => engine.CreateDatabaseAsync("Sales", CancellationToken.None).AsTask());
                AssertStorageFailure(error, create: true).ShouldBeOfType<StorageOfflineException>();
                pause.Syncs.ShouldBe(1);
                engine.TryGetDatabase("Sales", out _).ShouldBeFalse();
            }
            var before = Snapshot(directory);
            Directory.GetFiles(directory).Select(Path.GetFileName).ShouldBe(StorageFiles(), ignoreOrder: true);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var retry = await builder.BuildAsync(CancellationToken.None);

            // Act
            var refusal = await Should.ThrowAsync<DatabaseException>(() => retry.CreateDatabaseAsync("Sales", CancellationToken.None).AsTask());

            // Assert
            AssertRemedy(refusal, "page-one-sidecars");
            AssertSnapshot(directory, before);
            await retry.DropDatabaseAsync("Sales", CancellationToken.None);
            await retry.CreateDatabaseAsync("Sales", CancellationToken.None);
            retry.TryGetDatabase("Sales", out _).ShouldBeTrue();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static Exception AssertStorageFailure(DatabaseException failure, bool create)
    {
        failure.ShouldBeOfType<DatabaseException>();
        var cause = failure.InnerException.ShouldNotBeNull();
        string message = create
            ? "Database 'Sales' could not be created because a storage operation failed. Create it again after the condition is resolved. "
            : "Database 'Sales' could not be opened because a storage operation failed. Retry OpenDatabaseAsync after the condition is resolved. ";
        var detail = create ? StorageOfflineException.Find(cause)?.InnerException : null;
        failure.Message.ShouldBe(message + (detail ?? cause).Message);
        if (create) { failure.Message.ShouldNotContain("OpenDatabaseAsync"); }
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(storageCode);
        diagnostic.Message.ShouldBe(failure.Message);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        return cause;
    }

    private sealed partial class FailingStrategy
    {
        private readonly Exception _failure;
        private readonly bool _exists;

        internal FailingStrategy(Exception failure, bool exists)
        {
            _failure = failure;
            _exists = exists;
        }
    }
}
