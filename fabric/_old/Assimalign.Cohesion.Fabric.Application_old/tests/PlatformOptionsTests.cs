using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class PlatformOptionsTests
{
    // guards #6 platform-block-for-an-untargeted-platform
    [Fact(DisplayName = "Cohesion Test [Fabric] - ApplyPlatformOptions: Should refuse options for an untargeted platform")]
    public void ApplyPlatformOptions_UntargetedPlatformOptions_ShouldRefuse()
    {
        // Arrange
        var app = CreateLocalApp();
        var declaration = new GatewayDeclaration { Listeners = new() { ["https"] = new() { Port = 443 } } };
        ((IFabricPlatformOptionsCollection)declaration).SetPlatformOptions(Platforms.TestCluster, new TestClusterBlock());

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddGateway("public", declaration));

        // Assert
        exception.Message.ShouldBe(
            "'public': it has a TestCluster block, and application 'reports' does not target testcluster. Add "
            + "Platforms.TestCluster to CreateBuilder, or remove the block.");
    }

    // guards #7 hatch-block-for-an-untargeted-platform
    [Fact(DisplayName = "Cohesion Test [Fabric] - ApplyPlatformOptions: Should refuse hatch options for an untargeted platform")]
    public void ApplyPlatformOptions_UntargetedHatchOptions_ShouldRefuse()
    {
        // Arrange
        var app = CreateLocalApp();
        var hatch = new WorkloadHatch();
        ((IFabricPlatformOptionsCollection)hatch).SetPlatformOptions(Platforms.TestCluster, new TestClusterBlock());

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { WorkloadHatch = hatch }));

        // Assert
        exception.Message.ShouldBe(
            "'api': it has a TestCluster block, and application 'reports' does not target testcluster. Add "
            + "Platforms.TestCluster to CreateBuilder, or remove the block.");
    }

    // guards #8 kubernetes-block-in-the-inprocess-section
    [Fact(DisplayName = "Cohesion Test [Fabric] - ApplyPlatformOptions: Should refuse options for another target in the in-process section")]
    public void ApplyPlatformOptions_OtherPlatformOptionsInInProcessSection_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var declaration = new GatewayDeclaration { Listeners = new() { ["https"] = new() { Port = 443 } } };
        ((IFabricPlatformOptionsCollection)declaration).SetPlatformOptions(Platforms.TestCluster, new TestClusterBlock());

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.InProcess.Networking.AddGateway("local-only", declaration));

        // Assert
        exception.Message.ShouldBe(
            "'local-only': it is declared for inprocess only, so its TestCluster block would never be read. Remove "
            + "it.");
    }

    // guards #9 inprocess-hatch-block-in-the-kubernetes-section
    [Fact(DisplayName = "Cohesion Test [Fabric] - ApplyPlatformOptions: Should refuse in process hatch in other platform section")]
    public void ApplyPlatformOptions_InProcessHatchInOtherPlatformSection_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var hatch = new WorkloadHatch { InProcess = new() { ContentRoot = "wwwroot" } };

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestCluster.TestPrograms.Add<Projects.Program>("api", new() { WorkloadHatch = hatch }));

        // Assert
        exception.Message.ShouldBe(
            "'api': it is declared for testcluster only, so its InProcess block would never be read. Remove it.");
    }

    // guards #28 platform-block-written-after-add
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetPlatformOptions: Should refuse declaration already added")]
    public void SetPlatformOptions_DeclarationAlreadyAdded_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        GatewayDeclaration? kept = null;
        app.Networking.AddGateway("internal", new() { ["https"] = new() { Port = 443 } }, options => kept = options);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            ((IFabricPlatformOptionsCollection)kept!).SetPlatformOptions(Platforms.TestCluster, new TestClusterBlock()));

        // Assert
        exception.Message.ShouldBe(
            "'internal' is already declared, and a declared resource cannot change. Write TestCluster = new() { ... "
            + "} where the block or the declaration that holds it is written.");
    }

    // guards #29 hatch-block-written-after-the-hatch-is-in-a-declaration
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetPlatformOptions: Should refuse hatch already attached")]
    public void SetPlatformOptions_HatchAlreadyAttached_ShouldRefuse()
    {
        // Arrange
        var kept = new WorkloadHatch { Ports = [new("metrics", 9090)] };
        _ = new TestProgramDeclaration { WorkloadHatch = kept };

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            ((IFabricPlatformOptionsCollection)kept).SetPlatformOptions(Platforms.TestCluster, new TestClusterBlock()));

        // Assert
        exception.Message.ShouldBe(
            "This hatch is already part of a declaration, which cannot change. Write TestCluster = new() { ... } "
            + "where the block or the declaration that holds it is written.");
    }

    // guards #79 null-platform-block
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetPlatformOptions: Should refuse null options")]
    public void SetPlatformOptions_NullOptions_ShouldRefuse()
    {
        // Arrange
        var declaration = new GatewayDeclaration { Listeners = new() { ["https"] = new() { Port = 443 } } };

        // Act
        var exception = Should.Throw<FabricDeclarationException>(() =>
            ((IFabricPlatformOptionsCollection)declaration).SetPlatformOptions(Platforms.TestCluster, null!));

        // Assert
        exception.Message.ShouldBe(
            "TestCluster = null is not a way to leave TestCluster out. Remove the line. If the value comes from a "
            + "variable, the variable is null when the AppHost runs.");
    }

    // guards #98 kubernetes-block-reads-an-inprocess-only-output
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReferenceFromPlatformOptions: Should refuse output from different platform")]
    public void ReferenceFromPlatformOptions_OutputFromDifferentPlatform_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var local = app.InProcess.TestPrograms.Add<Projects.Program>("local");
        var declaration = new ExposureDeclaration { Target = AddProgram(app) };
        ((IFabricPlatformOptionsCollection)declaration).SetPlatformOptions(Platforms.TestCluster, new TestClusterBlock { StaticAddress = local.Url });

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", declaration));

        // Assert
        exception.Message.ShouldBe(
            "'public': StaticAddress in its TestCluster block reads 'local', which exists on inprocess only. A "
            + "TestCluster block is read on testcluster only: declare 'local' through app, or through app.TestCluster.");
    }
}
