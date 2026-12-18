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
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Development files: publish and removal report the folder name once")]
    public async Task Application_LocalLifecycle_ShouldReportPublicationAndRemovalOnce()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        using var recorder = new EventSourceRecorder(DatabaseHostingEventSource.Log, EventLevel.Informational);
        await using IHost application = program.CreateBuilder().Build();

        // Act
        await application.StartAsync(TestTimeout.Token());
        string name = Path.GetFileName(Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem());
        await application.StopAsync(TestTimeout.Token());
        await application.StopAsync(TestTimeout.Token());

        // Assert
        recorder.Events.ShouldNotContain(entry => entry.EventId == 0 || entry.EventId == 18);
        var published = recorder.Events.Where(entry => entry.EventId == 16).ShouldHaveSingleItem();
        published.EventName.ShouldBe("DevelopmentFilesPublished");
        published.Level.ShouldBe(EventLevel.Informational);
        published.PayloadNames.ShouldBe(["folderName", "fileCount"]);
        published.Payload.ShouldBe([name, 1]);
        var removed = recorder.Events.Where(entry => entry.EventId == 17).ShouldHaveSingleItem();
        removed.EventName.ShouldBe("DevelopmentFilesRemoved");
        removed.Level.ShouldBe(EventLevel.Informational);
        removed.PayloadNames.ShouldBe(["folderName"]);
        removed.Payload.ShouldBe([name]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Development files: an unavailable directory warns without preventing startup")]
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
        recorder.Events.ShouldNotContain(entry => entry.EventId == 0 || entry.EventId == 16 || entry.EventId == 17);
        var failed = recorder.Events.Where(entry => entry.EventId == 18).ShouldHaveSingleItem();
        failed.EventName.ShouldBe("DevelopmentFilesFailed");
        failed.Level.ShouldBe(EventLevel.Warning);
        failed.PayloadNames.ShouldBe(["operation", "exceptionType", "exceptionMessage"]);
        failed.Payload![0].ShouldBe("publish");
        failed.Payload[1].ShouldBe(typeof(IOException).FullName);
        string message = failed.Payload[2].ShouldBeOfType<string>();
        message.ShouldNotBeNullOrEmpty();
        message.ShouldNotContain(Path.GetDirectoryName(program.RunDirectory)!, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Development files: a symbolic link is refused before chmod or publication")]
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
        Directory.GetFileSystemEntries(target).ShouldBeEmpty();
        File.GetUnixFileMode(target).HasFlag(UnixFileMode.GroupRead).ShouldBeTrue();
        recorder.Events.ShouldHaveSingleItem().EventId.ShouldBe(18);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Development files: removal failure warns and the host still drains")]
    public async Task Stop_DirectoryInPlaceOfFile_ShouldReportFailureAndDrain()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        using var recorder = new EventSourceRecorder(DatabaseHostingEventSource.Log, EventLevel.Warning);
        await using IHost application = program.CreateBuilder().Build();
        await application.StartAsync(TestTimeout.Token());
        string path = Path.Combine(Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem(), DatabaseDevelopmentFile.FileName);
        File.Delete(path);
        Directory.CreateDirectory(path);

        // Act
        await application.StopAsync(TestTimeout.Token());

        // Assert
        application.Context.State.ShouldBe(HostState.Stopped);
        var failed = recorder.Events.ShouldHaveSingleItem();
        failed.EventId.ShouldBe(18);
        failed.Payload![0].ShouldBe("remove");
        failed.Payload[2].ShouldBeOfType<string>().ShouldNotContain(program.RunDirectory, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Development files: failed replacement cleans up the temporary file")]
    public async Task Start_FailedReplacement_ShouldLeaveNoTemporaryFile()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        var composition = program.CreateBuilder().BuildComposition();
        await using IHost application = new DatabaseApplication(composition);
        string folder = Path.Combine(program.RunDirectory, composition.DevelopmentFiles.ShouldNotBeNull().FolderName);
        Directory.CreateDirectory(Path.Combine(folder, DatabaseDevelopmentFile.FileName));
        using var recorder = new EventSourceRecorder(DatabaseHostingEventSource.Log, EventLevel.Warning);

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        application.Context.State.ShouldBe(HostState.Started);
        Directory.GetFiles(folder).ShouldBeEmpty();
        recorder.Events.ShouldHaveSingleItem().EventId.ShouldBe(18);
    }
}
