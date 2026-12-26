using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(FormatProbeRecoveryTests))]
public sealed class FormatProbePreScanTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Formats 35 and 36 refuse clean and recovered crash views without changing any file (#1744, #1787, #1778)")]
    [InlineData(false, 35)]
    [InlineData(true, 35)]
    [InlineData(false, 36)]
    [InlineData(true, 36)]
    public async Task Open_EarlierFormat_ShouldRefuseRepeatedlyWithoutWrites(bool clean, int format)
    {
        // Arrange: the crash fixture includes committed changes and uncommitted
        // full page images. Clean mode finishes with a checkpoint.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-sql-format" + format + "-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SqlFormatProbe.SeedAsync(root, (clean ? "clean-" : "") + "format" + format);
            if (!clean) { FormatProbeCrash.AssertUncommittedImages(root); }
            var before = FormatProbeCrash.Snapshot(root);

            // Act / Assert: dispose and repeat, comparing data, logs, backups and sidecars.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await using (var engine = SqlDatabaseEngine.Create("format35-probe", new() { RootPath = root }))
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                        await engine.OpenDatabaseAsync("probe", CancellationToken.None));
                    failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS06041");
                    failure.Message.ShouldContain($"uses data-storage format {format}", Case.Sensitive);
                    failure.Message.ShouldContain("supports only format 53", Case.Sensitive);
                }
                FormatProbeCrash.AssertUnchanged(root, before);
            }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Unclean format 34 refuses before alternate-owner validation and preserves every byte (#1744, #1777)")]
    public async Task Open_Format34WithInvalidAlternateOwner_ShouldRefuseRecoveredFormatWithoutWrites()
    {
        // Arrange: the catalog marker and poisoned root are committed in the journal.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-sql-format34-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SqlFormatProbe.SeedAsync(root, "format34-owner");
            FormatProbeCrash.AssertUncommittedImages(root);
            var before = FormatProbeCrash.Snapshot(root);

            // Act: repeat the refusal to prove that the first attempt did not scrub or checkpoint.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await using (var engine = SqlDatabaseEngine.Create("format34-probe", new() { RootPath = root }))
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("probe", CancellationToken.None));

                    // Assert: physical-owner attachment would report corruption instead.
                    failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS06041");
                    failure.Message.ShouldContain("34", Case.Sensitive);
                    failure.Message.ShouldContain("supports only format 53", Case.Sensitive);
                }
                FormatProbeCrash.AssertUnchanged(root, before);
            }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Open: the storage strategy sees the cancellation of the last caller (#1744)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_CallerCancels_ShouldCancelTheStrategy(bool clean)
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-sql-prescan-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SqlFormatProbe.SeedAsync(root, clean ? "clean-current" : "current");
            var strategy = new TrackingStrategy(root);
            await using var engine = SqlDatabaseEngine.Create("probe", new() { RootPath = root, StorageStrategy = strategy });
            using var cancellation = new CancellationTokenSource();
            strategy.Opening = cancellation.Cancel;

            // Act.
            await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("probe", cancellation.Token));

            // Assert.
            strategy.Canceled.ShouldBe([true]);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Pre-scan: built-in memory strategy forwards cancellation (#1744)")]
    public void OpenStorage_CanceledMemoryPreScan_ShouldThrowCancellation()
    {
        // Arrange.
        var strategy = new InMemorySqlStorageStrategy();
        using (strategy.CreateStorage("probe")) { }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act and assert.
        Should.Throw<OperationCanceledException>(() => strategy.OpenStorage("probe", cancellationToken: cancellation.Token));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Pre-scan: built-in file strategy forwards cancellation (#1744)")]
    public void OpenStorage_CanceledFilePreScan_ShouldThrowCancellation()
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-sql-cancel-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var strategy = new FileSystemSqlStorageStrategy(root);
            using (strategy.CreateStorage("probe")) { }
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            // Act and assert.
            Should.Throw<OperationCanceledException>(() => strategy.OpenStorage("probe", cancellationToken: cancellation.Token));
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    private sealed class TrackingStrategy : SqlStorageStrategy
    {
        private readonly FileSystemSqlStorageStrategy _inner;

        internal TrackingStrategy(string root) => _inner = new FileSystemSqlStorageStrategy(root);

        internal Action? Opening { get; set; }
        internal List<bool> Canceled { get; } = [];

        public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
        {
            Opening?.Invoke();
            Canceled.Add(cancellationToken.IsCancellationRequested);
            return _inner.OpenStorage(databaseName, resume, cancellationToken);
        }

        public override SqlStorage CreateStorage(string databaseName) => _inner.CreateStorage(databaseName);
        public override void DropStorage(string databaseName) => _inner.DropStorage(databaseName);
        public override bool StorageExists(string databaseName) => _inner.StorageExists(databaseName);
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => _inner.GetDatabaseNames();
    }
}
