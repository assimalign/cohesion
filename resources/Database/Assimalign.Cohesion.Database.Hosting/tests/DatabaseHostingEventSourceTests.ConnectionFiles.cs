using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed partial class DatabaseHostingEventSourceTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Connection file: publish and removal report just the file name once")]
    public async Task Application_LocalLifecycle_ShouldReportPublicationAndRemovalOnce()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        using var recorder = new EventSourceRecorder(DatabaseHostingEventSource.Log, EventLevel.Informational);
        await using IHost application = program.CreateBuilder().Build();

        // Act
        await application.StartAsync(TestTimeout.Token());
        string name = Path.GetFileName(Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem());
        await application.StopAsync(TestTimeout.Token());
        await application.StopAsync(TestTimeout.Token());

        // Assert
        recorder.Events.ShouldNotContain(entry => entry.EventId == 0 || entry.EventId == 22);
        var published = recorder.Events.Where(entry => entry.EventId == 20).ShouldHaveSingleItem();
        published.EventName.ShouldBe("ConnectionFilePublished");
        published.Level.ShouldBe(EventLevel.Informational);
        published.PayloadNames.ShouldBe(["fileName", "resourceCount"]);
        published.Payload.ShouldBe([name, 1]);
        var removed = recorder.Events.Where(entry => entry.EventId == 21).ShouldHaveSingleItem();
        removed.EventName.ShouldBe("ConnectionFileRemoved");
        removed.Level.ShouldBe(EventLevel.Informational);
        removed.PayloadNames.ShouldBe(["fileName"]);
        removed.Payload.ShouldBe([name]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Connection file: an unavailable directory warns without preventing startup")]
    public async Task Start_RegularFileAsDirectory_ShouldReportFailureAndKeepRunning()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        File.WriteAllText(program.RunDirectory, "existing");
        using var recorder = new EventSourceRecorder(DatabaseHostingEventSource.Log, EventLevel.Informational);
        await using IHost application = program.CreateBuilder().Build();

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        application.Context.State.ShouldBe(HostState.Started);
        File.ReadAllText(program.RunDirectory).ShouldBe("existing");
        recorder.Events.ShouldNotContain(entry => entry.EventId == 0 || entry.EventId == 20 || entry.EventId == 21);
        var failed = recorder.Events.Where(entry => entry.EventId == 22).ShouldHaveSingleItem();
        failed.EventName.ShouldBe("ConnectionFileFailed");
        failed.Level.ShouldBe(EventLevel.Warning);
        failed.PayloadNames.ShouldBe(["operation", "exceptionType", "exceptionMessage"]);
        failed.Payload![0].ShouldBe("publish");
        failed.Payload[1].ShouldBe(typeof(IOException).FullName);
        string message = failed.Payload[2].ShouldBeOfType<string>();
        message.ShouldNotBeNullOrEmpty();
        message.ShouldNotContain(Path.GetDirectoryName(program.RunDirectory)!, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Connection file: a symbolic link is refused before chmod or publication")]
    public async Task Start_LinkedDirectory_ShouldWarnAndLeaveTargetUntouched()
    {
        // Arrange
        if (OperatingSystem.IsWindows()) { return; }
        using var program = new LocalDatabaseProgram();
        string target = program.RunDirectory + "-target";
        Directory.CreateDirectory(target);
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        Directory.CreateSymbolicLink(program.RunDirectory, target);
        using var recorder = new EventSourceRecorder(DatabaseHostingEventSource.Log, EventLevel.Warning);
        await using IHost application = program.CreateBuilder().Build();

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        application.Context.State.ShouldBe(HostState.Started);
        Directory.GetFiles(target).ShouldBeEmpty();
        File.GetUnixFileMode(target).HasFlag(UnixFileMode.GroupRead).ShouldBeTrue();
        recorder.Events.ShouldHaveSingleItem().EventId.ShouldBe(22);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Connection file: removal failure warns and the host still drains")]
    public async Task Stop_DirectoryInPlaceOfFile_ShouldReportFailureAndDrain()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        using var recorder = new EventSourceRecorder(DatabaseHostingEventSource.Log, EventLevel.Warning);
        await using IHost application = program.CreateBuilder().Build();
        await application.StartAsync(TestTimeout.Token());
        string path = Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem();
        File.Delete(path);
        Directory.CreateDirectory(path);

        // Act
        await application.StopAsync(TestTimeout.Token());

        // Assert
        application.Context.State.ShouldBe(HostState.Stopped);
        var failed = recorder.Events.ShouldHaveSingleItem();
        failed.EventId.ShouldBe(22);
        failed.Payload![0].ShouldBe("remove");
        failed.Payload[2].ShouldBeOfType<string>().ShouldNotContain(program.RunDirectory, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Connection file: failed replacement cleans up the temporary file")]
    public async Task Start_FailedReplacement_ShouldLeaveNoTemporaryFile()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        var composition = program.CreateBuilder().BuildComposition();
        await using IHost application = new DatabaseApplication(composition);
        Directory.CreateDirectory(Path.Combine(program.RunDirectory, composition.ConnectionFile.ShouldNotBeNull().FileName));
        using var recorder = new EventSourceRecorder(DatabaseHostingEventSource.Log, EventLevel.Warning);

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        application.Context.State.ShouldBe(HostState.Started);
        Directory.GetFiles(program.RunDirectory).ShouldBeEmpty();
        recorder.Events.ShouldHaveSingleItem().EventId.ShouldBe(22);
    }
}
