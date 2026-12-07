using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Programs.Tests;

public sealed class ProgramDeclarationContextTests
{
    // guards #23 image-in-the-callback-of-a-workload-with-a-project
    [Fact(DisplayName = "Cohesion Test [Fabric] - Source: Should refuse callback supplies project and image")]
    public void Source_CallbackSuppliesProjectAndImage_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload<Projects.Workload>("job", options =>
                {
                    options.Image = "example.com/job:1";
                }));

        // Assert
        exception.Message.ShouldBe(
            "'job': a program has one source, a project as the verb's type argument (AddWorkload<Projects.X>) or "
            + "Image = \"...\". This one has both: remove one.");
    }

    // guards #33 workload-with-a-project-and-an-image
    [Fact(DisplayName = "Cohesion Test [Fabric] - Source: Should refuse object supplies project and image")]
    public void Source_ObjectSuppliesProjectAndImage_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload<Projects.Workload>("job", new()
                {
                    Image = "example.com/job:1",
                }));

        // Assert
        exception.Message.ShouldBe(
            "'job': a program has one source, a project as the verb's type argument (AddWorkload<Projects.X>) or "
            + "Image = \"...\". This one has both: remove one.");
    }

    // guards #34 workload-with-no-source
    [Fact(DisplayName = "Cohesion Test [Fabric] - Source: Should refuse no project or image")]
    public void Source_NoProjectOrImage_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload("job", new() { Scale = 1 }));

        // Assert
        exception.Message.ShouldBe(
            "'job': a program has one source, a project as the verb's type argument (AddWorkload<Projects.X>) or "
            + "Image = \"...\". This one has neither.");
    }

    // guards #63 hatch-redeclares-a-predefined-port
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddPorts: Should refuse hatch repeats predefined port")]
    public void AddPorts_HatchRepeatsPredefinedPort_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestStores.Add<Projects.Store>("db", new() { WorkloadHatch = new() { Ports = [new("sql", 5432)] } }));

        // Assert
        exception.Message.ShouldBe(
            "'db': the type already predefines port sql 5432/Tcp. The hatch adds ports the type does not have: "
            + "remove this one.");
    }

    // guards #64 hatch-port-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddPorts: Should refuse duplicate hatch port")]
    public void AddPorts_DuplicateHatchPort_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                WorkloadHatch = new() { Ports = [new("metrics", 9090), new("metrics", 9091)] },
            }));

        // Assert
        exception.Message.ShouldBe(
            "'api': The hatch has port metrics 9090/Tcp and port metrics 9091/Tcp. A name, and a number with its "
            + "protocol, is written once.");
    }

    // guards #65 hatch-instances-zero
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportInstances: Should refuse zero instances")]
    public void ReportInstances_ZeroInstances_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestCluster.TestTunnel.Add<TestTunnelProject>("site-vpn", new()
            {
                WorkloadHatch = new() { Instances = 0 },
            }));

        // Assert
        exception.Message.ShouldBe("'site-vpn': Instances = 0 is not a count. Write 1 or more.");
    }

    // guards #90 image-empty
    [Fact(DisplayName = "Cohesion Test [Fabric] - Source: Should refuse empty image")]
    public void Source_EmptyImage_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Workloads.AddWorkload("job", new() { Image = "" }));

        // Assert
        exception.Message.ShouldBe(
            "'job': Image = \"\" is not an image. Write its registry, name and tag, for example "
            + "\"ghcr.io/bookstore/archiver:1.4\".");
    }
}
