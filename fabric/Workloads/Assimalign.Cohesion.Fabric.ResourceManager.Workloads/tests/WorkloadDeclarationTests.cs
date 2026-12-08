using System;

using Assimalign.Cohesion.Fabric.Application.Hosting;
using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.ResourceManager.Workloads.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Workloads.Tests;

public sealed class WorkloadDeclarationTests
{
    // guards #53 mount-path-without-slash
    [Fact(DisplayName = "Cohesion Test [Workloads] - CreateMount: Should refuse relative path")]
    public void CreateMount_RelativePath_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var data = TestVolume.Add(app, "data");

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            new Mount(data, "data"));

        // Assert
        exception.Message.ShouldBe("'data' is not a mount path. Write an absolute path, for example \"/var/lib/data\".");
    }

    // guards #54 stateful-workload-with-a-scale
    [Fact(DisplayName = "Cohesion Test [Workloads] - AddWorkload: Should refuse scaled stateful workload")]
    public void AddWorkload_ScaledStatefulWorkload_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload("job", new()
            {
                Image = "example.com/job:1",
                Stateful = true,
                Scale = 3,
            }));

        // Assert
        exception.Message.ShouldBe(
            "'job': a stateful workload has one writer per volume, so it runs one instance. Remove Scale, or remove "
            + "Stateful = true.");
    }

    // guards #55 mount-on-a-workload-that-is-not-stateful
    [Fact(DisplayName = "Cohesion Test [Workloads] - AddWorkload: Should refuse stateless workload with mount")]
    public void AddWorkload_StatelessWorkloadWithMount_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var data = TestVolume.Add(app, "data");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload("job", new()
            {
                Image = "example.com/job:1",
                Mounts = [new(data, "/data")],
            }));

        // Assert
        exception.Message.ShouldBe("'job': it mounts a volume, so it is stateful. Write Stateful = true.");
    }

    // guards #76 null-volume-in-a-mount
    [Fact(DisplayName = "Cohesion Test [Workloads] - CreateMount: Should refuse null volume")]
    public void CreateMount_NullVolume_ShouldRefuse()
    {
        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            new Mount(null!, "/data"));

        // Assert
        exception.Message.ShouldBe(
            "A mount has a volume and a path, and one of the two is null. Write new(volume, \"/var/lib/data\").");
    }

    // guards #133 class-stateful-without-stateful
    [Fact(DisplayName = "Cohesion Test [Workloads] - AddWorkload: Should refuse stateful class without state")]
    public void AddWorkload_StatefulClassWithoutState_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload("job", new()
            {
                Image = "example.com/job:1",
                Class = WorkloadClass.Stateful,
            }));

        // Assert
        exception.Message.ShouldBe(
            "'job': Class = WorkloadClass.Stateful places it with the stateful workloads, and it is not stateful. "
            + "Write Stateful = true in place of Class.");
    }

    // guards #134 stateful-with-another-class
    [Fact(DisplayName = "Cohesion Test [Workloads] - AddWorkload: Should refuse stateful with conflicting class")]
    public void AddWorkload_StatefulWithConflictingClass_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload("job", new()
            {
                Image = "example.com/job:1",
                Stateful = true,
                Class = WorkloadClass.Stateless,
            }));

        // Assert
        exception.Message.ShouldBe(
            "'job': Stateful = true places it in the stateful class, and Class = WorkloadClass.Stateless says "
            + "another. Remove Class, or remove Stateful = true and its mounts.");
    }

    // guards #135 two-volumes-at-one-path
    [Fact(DisplayName = "Cohesion Test [Workloads] - AddWorkload: Should refuse two volumes at one path")]
    public void AddWorkload_TwoVolumesAtOnePath_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var first = TestVolume.Add(app, "first");
        var second = TestVolume.Add(app, "second");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload("job", new()
            {
                Image = "example.com/job:1",
                Stateful = true,
                Mounts = [new(first, "/data"), new(second, "/data")],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'job': Mounts puts 'first' and 'second' at /data. One path holds one volume: give the second another "
            + "path.");
    }

    // guards #136 read-write-once-volume-in-two-workloads
    [Fact(DisplayName = "Cohesion Test [Workloads] - AddWorkload: Should refuse read write once volume already mounted")]
    public void AddWorkload_ReadWriteOnceVolumeAlreadyMounted_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var data = TestVolume.Add(app, "data");
        app.Workloads.AddWorkload("one", new()
        {
            Image = "example.com/job:1",
            Stateful = true,
            Mounts = [new(data, "/d")],
        });

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload("two", new()
            {
                Image = "example.com/job:1",
                Stateful = true,
                Mounts = [new(data, "/d")],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'two': volume 'data' is ReadWriteOnce, and 'one' already mounts it. Give this workload a volume of its "
            + "own, or write AccessMode = VolumeAccessMode.ReadWriteMany on the volume.");
    }

    private static FabricApplicationBuilder CreateApp(string name = "reports")
        => FabricApplication.CreateBuilder(name, AuthoringTestPlatform.Local);
}
