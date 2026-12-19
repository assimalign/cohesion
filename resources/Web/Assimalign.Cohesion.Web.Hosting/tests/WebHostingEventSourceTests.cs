using System;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Logging;
using Assimalign.Cohesion.Testing;
using Assimalign.Cohesion.Web.Hosting.Internal;
using Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;

namespace Assimalign.Cohesion.Web.Hosting.Tests;

/// <summary>
/// Verifies the Web host's development file diagnostics and default forwarding.
/// </summary>
[Collection(nameof(TelemetryCollection))]
public sealed class WebHostingEventSourceTests
{
    private const string source = "Assimalign.Cohesion.Web.Hosting";

    /// <summary>
    /// The assembly name identifies the provider.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - EventSource: provider name matches its assembly")]
    public void GetName_WebHostingEventSource_ShouldEqualAssemblyName()
    {
        string name = EventSource.GetName(typeof(WebHostingEventSource));

        name.ShouldBe(typeof(WebHostingEventSource).Assembly.GetName().Name);
        name.ShouldBe(source);
    }

    /// <summary>
    /// Every event has a valid manifest and payload.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - EventSource: strict manifest generation succeeds")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only this untrimmed test reflects over the event source manifest.")]
    [UnconditionalSuppressMessage("Trimming", "IL2111", Justification = "Only this untrimmed test reflects over the event source manifest.")]
    public void GenerateManifest_StrictMode_ShouldSucceed()
    {
        string? manifest = EventSource.GenerateManifest(typeof(WebHostingEventSource), null, EventManifestOptions.Strict);

        manifest.ShouldNotBeNull().ShouldContain(source, Case.Sensitive);
    }

    /// <summary>
    /// Publish and removal each reach the listener and the configured sink once.
    /// </summary>
    /// <returns>The lifecycle event check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - EventSource: publish and removal report the folder name once")]
    public async Task StartAsync_LocalLifecycle_ShouldForwardEachEventOnceAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        using var recorder = new EventSourceRecorder(WebHostingEventSource.Log, EventLevel.Informational);
        var provider = new RecordingLoggerProvider();
        var builder = program.CreateBuilder();
        builder.Logging.AddProvider(provider).SetMinimumLevel(LogLevel.Information);
        await using IHost app = builder.Build();

        // Act
        await app.StartAsync(CancellationToken.None);
        string name = Path.GetFileName(Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem());
        await app.StopAsync(CancellationToken.None);
        await app.StopAsync(CancellationToken.None);

        // Assert
        recorder.Events.Select(entry => entry.EventId).ShouldBe([1, 2]);
        var published = recorder.Events.First();
        published.EventName.ShouldBe("DevelopmentFilesPublished");
        published.Level.ShouldBe(EventLevel.Informational);
        published.PayloadNames.ShouldBe(["folderName", "fileCount"]);
        published.Payload.ShouldBe([name, 1]);
        var removed = recorder.Events.Last();
        removed.EventName.ShouldBe("DevelopmentFilesRemoved");
        removed.Level.ShouldBe(EventLevel.Informational);
        removed.PayloadNames.ShouldBe(["folderName"]);
        removed.Payload.ShouldBe([name]);
        provider.Entries.Where(entry => entry.Category == source).Select(entry => entry.Attributes["EventName"])
            .ShouldBe(["DevelopmentFilesPublished", "DevelopmentFilesRemoved"]);
    }

    /// <summary>
    /// File system errors cannot block startup or expose the profile path.
    /// </summary>
    /// <returns>The failure payload check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - EventSource: failed publication warns without exposing a directory")]
    public async Task StartAsync_UnavailableDirectory_ShouldWarnAndKeepRunningAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        File.WriteAllText(program.RunDirectory, "existing");
        using var recorder = new EventSourceRecorder(WebHostingEventSource.Log, EventLevel.Informational);
        await using IHost app = program.CreateBuilder().Build();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        app.Context.State.ShouldBe(HostState.Started);
        File.ReadAllText(program.RunDirectory).ShouldBe("existing");
        var failed = recorder.Events.ShouldHaveSingleItem();
        failed.EventId.ShouldBe(3);
        failed.EventName.ShouldBe("DevelopmentFilesFailed");
        failed.Level.ShouldBe(EventLevel.Warning);
        failed.PayloadNames.ShouldBe(["operation", "exceptionType", "exceptionMessage"]);
        failed.Payload![0].ShouldBe("publish");
        failed.Payload[1].ShouldBe(typeof(IOException).FullName);
        string message = failed.Payload[2].ShouldBeOfType<string>();
        message.ShouldNotBeNullOrEmpty();
        message.ShouldNotContain(Path.GetDirectoryName(program.RunDirectory)!, Case.Sensitive);
    }

    /// <summary>
    /// A file replaced by a directory cannot be unlinked. The application still stops.
    /// </summary>
    /// <returns>The removal failure check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - EventSource: failed removal warns once without exposing a directory")]
    public async Task StopAsync_ReplacedFile_ShouldWarnAndKeepStoppingAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        using var recorder = new EventSourceRecorder(WebHostingEventSource.Log, EventLevel.Informational);
        await using IHost app = program.CreateBuilder().Build();
        await app.StartAsync(CancellationToken.None);
        string file = Path.Combine(Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem(), WebDevelopmentFile.FileName);
        File.Delete(file);
        Directory.CreateDirectory(file);

        // Act
        await app.StopAsync(CancellationToken.None);

        // Assert
        app.Context.State.ShouldBe(HostState.Stopped);
        Directory.Exists(file).ShouldBeTrue();
        recorder.Events.Select(entry => entry.EventId).ShouldBe([1, 3]);
        var failed = recorder.Events.Last();
        failed.Level.ShouldBe(EventLevel.Warning);
        failed.Payload![0].ShouldBe("remove");
        failed.Payload[1].ShouldBeOfType<string>().ShouldNotBeNullOrEmpty();
        failed.Payload[2].ShouldBeOfType<string>().ShouldNotContain(Path.GetDirectoryName(program.RunDirectory)!, Case.Sensitive);
    }

    /// <summary>
    /// A redirected run directory is refused before changing permissions or writing.
    /// </summary>
    /// <returns>The symbolic link check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - EventSource: a linked directory warns and stays untouched")]
    public async Task StartAsync_LinkedDirectory_ShouldRefusePublicationAsync()
    {
        // Arrange
        if (OperatingSystem.IsWindows()) { return; }
        using var program = new LocalWebProgram();
        string target = program.RunDirectory + "-target";
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(program.RunDirectory, target);
        using var recorder = new EventSourceRecorder(WebHostingEventSource.Log, EventLevel.Informational);
        await using IHost app = program.CreateBuilder().Build();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        Directory.GetFileSystemEntries(target).ShouldBeEmpty();
        recorder.Events.ShouldHaveSingleItem().EventId.ShouldBe(3);
    }
}
