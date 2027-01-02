using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[CollectionDefinition(nameof(FormatProbeRecoveryTests), DisableParallelization = true)]
[Collection(nameof(FormatProbeRecoveryTests))]
public sealed class FormatProbeRecoveryTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Probe fixture: uncommitted brackets journal their own full page image (#1744)")]
    public async Task Seed_UncommittedFirstTouch_ShouldContainUncommittedImage()
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-Sql-image-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Act.
            await SqlFormatProbe.SeedAsync(root);

            // Assert.
            Directory.GetFiles(root, "*.page", SearchOption.AllDirectories).ShouldHaveSingleItem();
            FormatProbeCrash.AssertUncommittedImages(root);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Open: a crash restart emits one physical recovery (#1744)")]
    public async Task Open_CrashRestart_ShouldEmitOneRecovery()
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-Sql-telemetry-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SqlFormatProbe.SeedAsync(root);
            await using var engine = SqlDatabaseEngine.Create("probe", new() { RootPath = root });
            var eventSource = EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Storage");
            using var recorder = new EventSourceRecorder(eventSource, EventLevel.Verbose);
            EmitUnrelatedStorageEvents();

            // Act.
            await engine.OpenDatabaseAsync("probe", CancellationToken.None);

            // Assert.
            ForDatabase(recorder).Count(e => e.EventName == "RecoveryStart").ShouldBe(1);
            ForDatabase(recorder).Count(e => e.EventName == "RecoveryStop").ShouldBe(1);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Open: a clean older format is refused unchanged through writable storage (#1744)")]
    [InlineData("clean-legacy")]
    [InlineData("clean-index")]
    public async Task Open_CleanOlderFormat_ShouldRefuseUnchangedThroughWritablePath(string mode)
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-Sql-clean-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SqlFormatProbe.SeedAsync(root, mode);
            var before = FormatProbeCrash.Snapshot(root);
            await using var engine = SqlDatabaseEngine.Create("probe", new() { RootPath = root });
            var eventSource = EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Storage");
            using var recorder = new EventSourceRecorder(eventSource, EventLevel.Verbose);
            EmitUnrelatedStorageEvents();

            // Act.
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("probe", CancellationToken.None));
            await engine.DisposeAsync();

            // Assert: the refusal is a recovery that did not succeed, and no open that could close.
            ForDatabase(recorder).Count(e => e.EventName == "RecoveryStart").ShouldBe(1);
            var stop = ForDatabase(recorder).Where(e => e.EventName == "RecoveryStop").ShouldHaveSingleItem();
            stop.Payload![stop.PayloadNames!.IndexOf("status")].ShouldBe("Error");
            ForDatabase(recorder).ShouldNotContain(e => e.EventName == "StorageClosed");
            if (mode == "clean-index") { failure.Message.ShouldContain("CK06101", Case.Sensitive); }
            else { failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041"); }
            ForDatabase(recorder).Where(e => e.EventId is 10 or 12).ShouldBeEmpty();
            FormatProbeCrash.AssertUnchanged(root, before);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Check: a storage whose pages are not a recovered view fails the invariant (#1744)")]
    public async Task Check_WritableStorage_ShouldFailInvariant()
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-Sql-invariant-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SqlFormatProbe.SeedAsync(root);
            var strategy = new FileSystemSqlStorageStrategy(root);
            using var writable = strategy.OpenStorage("probe");

            // Act.
            var failure = Should.Throw<InvalidOperationException>(() => SqlCreation.Check("probe", writable, writable.Data, false));

            // Assert.
            failure.Message.ShouldBe("A format check reads the recovered view of a storage, and this storage can write its files.");
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    private static IEnumerable<EventWrittenEventArgs> ForDatabase(EventSourceRecorder recorder)
        => recorder.Events.Where(e => e.PayloadNames?.IndexOf("database") is >= 0
            && e.Payload![e.PayloadNames.IndexOf("database")] is string database
            && database == "probe");

    private static void EmitUnrelatedStorageEvents()
    {
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        using (var seed = SqlStorage.Create(data, journal, backup, "telemetry-unrelated")) { }
        // The second checkpoint appends at a new logical position.
        using var reopenedJournal = new MemoryStream();
        reopenedJournal.Write(journal.ToArray());
        reopenedJournal.Position = 0;
        using var unrelated = SqlStorage.Open(new MemoryStream(data.ToArray()), reopenedJournal, new MemoryStream(backup.ToArray()));
    }
}
