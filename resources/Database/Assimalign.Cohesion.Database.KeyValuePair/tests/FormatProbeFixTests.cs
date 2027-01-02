using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

[CollectionDefinition(nameof(FormatProbeFixTests), DisableParallelization = true)]
[Collection(nameof(FormatProbeFixTests))]
public sealed class FormatProbeFixTests
{
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Probe fixture: uncommitted brackets journal their own full page image (#1744)")]
    public async Task Seed_UncommittedFirstTouch_ShouldContainUncommittedImage()
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-KeyValuePair-image-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Act.
            await KeyValueFormatProbe.SeedAsync(root);

            // Assert.
            Directory.GetFiles(root, "*.page", SearchOption.AllDirectories).ShouldHaveSingleItem();
            FormatProbeCrash.AssertUncommittedImages(root);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: a crash restart emits one physical recovery (#1744)")]
    public async Task Open_CrashRestart_ShouldEmitOneRecovery()
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-KeyValuePair-telemetry-" + Guid.NewGuid().ToString("N"));
        try
        {
            await KeyValueFormatProbe.SeedAsync(root);
            await using var engine = KeyValueDatabaseEngine.Create("probe", new() { RootPath = root });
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

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: a clean older format is refused unchanged through writable storage (#1744)")]
    [InlineData("clean-legacy")]
    [InlineData("clean-index")]
    public async Task Open_CleanOlderFormat_ShouldRefuseUnchangedThroughWritablePath(string mode)
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-KeyValuePair-clean-" + Guid.NewGuid().ToString("N"));
        try
        {
            await KeyValueFormatProbe.SeedAsync(root, mode);
            var before = FormatProbeCrash.Snapshot(root);
            await using var engine = KeyValueDatabaseEngine.Create("probe", new() { RootPath = root });
            var eventSource = EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Storage");
            using var recorder = new EventSourceRecorder(eventSource, EventLevel.Verbose);
            EmitUnrelatedStorageEvents();

            // Act.
            var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("probe", CancellationToken.None));
            await engine.DisposeAsync();

            // Assert: a real recovery pair proves the writable open ran before refusal. A refused open is no open to close.
            refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(mode == "clean-index" ? "CK06101" : "CV06107");
            ForDatabase(recorder).Count(e => e.EventName == "RecoveryStart").ShouldBe(1);
            ForDatabase(recorder).Count(e => e.EventName == "RecoveryStop").ShouldBe(1);
            ForDatabase(recorder).ShouldNotContain(e => e.EventName == "StorageClosed");
            // StorageOffline and ShutdownFlushSkipped belong to failed writes, not a clean refusal.
            ForDatabase(recorder).Where(e => e.EventId is 10 or 12).ShouldBeEmpty();
            FormatProbeCrash.AssertUnchanged(root, before);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Validate: a writable recovery view fails the invariant (#1744)")]
    public async Task Validate_WritableStorage_ShouldFailInvariant()
    {
        // Arrange.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-KeyValuePair-invariant-" + Guid.NewGuid().ToString("N"));
        try
        {
            await KeyValueFormatProbe.SeedAsync(root);
            var strategy = new FileSystemKeyValueStorageStrategy(root);
            using var writable = strategy.OpenStorage("probe");

            // Act
            var failure = Should.Throw<InvalidOperationException>(() => KeyValueCreation.Validate("probe", writable, writable.Data, false));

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
        using (var seed = KeyValueStorage.Create(data, journal, backup, "telemetry-unrelated")) { }
        // The second checkpoint appends at a new logical position.
        using var reopenedJournal = new MemoryStream();
        reopenedJournal.Write(journal.ToArray());
        reopenedJournal.Position = 0;
        using var unrelated = KeyValueStorage.Open(new MemoryStream(data.ToArray()), reopenedJournal, new MemoryStream(backup.ToArray()));
    }
}
