using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests;

[Collection(nameof(FabricApplicationRunnerTests))]
public sealed class ApplicationBuilderTests
{
    // guards #1 same-name-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - Declare: Should refuse duplicate resource name")]
    public void Declare_DuplicateResourceName_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        AddProgram(app);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            AddProgram(app));

        // Assert
        exception.Message.ShouldBe(
            "Testing.Programs/programs/api is declared twice in application 'reports'. Give the second resource "
            + "another name.");
    }

    // guards #2 bad-resource-name
    [Fact(DisplayName = "Cohesion Test [Fabric] - Declare: Should refuse invalid resource name")]
    public void Declare_InvalidResourceName_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<FabricDeclarationException>(() =>
            app.TestStores.Add<Projects.Store>("Orders_DB"));

        // Assert
        exception.Message.ShouldBe(
            "'Orders_DB' is not a resource name. Write lowercase letters, digits and hyphens, starting with a "
            + "letter, at most 63 characters, for example \"orders-db\".");
    }

    // guards #3 bad-application-name
    [Fact(DisplayName = "Cohesion Test [Fabric] - CreateBuilder: Should refuse invalid application name")]
    public void CreateBuilder_InvalidApplicationName_ShouldRefuse()
    {
        // Act
        var exception = Should.Throw<FabricDeclarationException>(() =>
            FabricApplication.CreateBuilder("Reports App", Platforms.InProcess));

        // Assert
        exception.Message.ShouldBe(
            "'Reports App' is not an application name. Write lowercase letters, digits and hyphens, starting with a "
            + "letter, at most 63 characters, for example \"orders\".");
    }

    // guards #4 platform-listed-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - CreateBuilder: Should refuse duplicate platform")]
    public void CreateBuilder_DuplicatePlatform_ShouldRefuse()
    {
        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            FabricApplication.CreateBuilder("reports", Platforms.TestCluster, Platforms.TestCluster));

        // Assert
        exception.Message.ShouldBe("Platform 'testcluster' is listed twice in CreateBuilder. List it once.");
    }

    // guards #5 platform-section-of-an-untargeted-platform
    [Fact(DisplayName = "Cohesion Test [Fabric] - CreateSection: Should refuse untargeted platform")]
    public void CreateSection_UntargetedPlatform_ShouldRefuse()
    {
        // Arrange
        var app = CreateLocalApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestCluster);

        // Assert
        exception.Message.ShouldBe(
            "Application 'reports' does not target testcluster, so app.TestCluster declares nothing. Add "
            + "Platforms.TestCluster to CreateBuilder, or remove this line.");
    }

    // guards #10 privileged-type-for-every-platform
    [Fact(DisplayName = "Cohesion Test [Fabric] - Declare: Should refuse unscoped privileged type")]
    public void Declare_UnscopedPrivilegedType_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestTunnel.Add<TestTunnelProject>("site-vpn"));

        // Assert
        exception.Message.ShouldBe(
            "'site-vpn' needs the host's network and NET_ADMIN from its platform, which not every platform can "
            + "give. Declare it through a platform's section, for example "
            + "app.Kubernetes.TestTunnel.Add<Projects.X>(\"site-vpn\", ...).");
    }

    // guards #11 privileged-type-on-a-platform-that-cannot-run-it
    [Fact(DisplayName = "Cohesion Test [Fabric] - Declare: Should refuse platform without required privileges")]
    public void Declare_PlatformWithoutRequiredPrivileges_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.InProcess.TestTunnel.Add<TestTunnelProject>("site-vpn"));

        // Assert
        exception.Message.ShouldBe(
            "The inprocess platform cannot give 'site-vpn' the host's network and NET_ADMIN. Declare it through a "
            + "platform that can.");
    }

    // guards #12 declaration-below-build
    [Fact(DisplayName = "Cohesion Test [Fabric] - Declare: Should refuse after Build")]
    public void Declare_AfterBuild_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        using var application = app.Build();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddEgressGateway("late"));

        // Assert
        exception.Message.ShouldBe(
            "The declaration of 'late' is written below Build. Move this line above Build.");
    }

    // guards #13 role-assignment-below-build
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleAssignment: Should refuse an assignment after Build")]
    public void AddRoleAssignment_AfterBuild_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        using var application = app.Build();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Authorization.AddRoleAssignment(PredefinedRole.Operator, Principal.Group("late")));

        // Assert
        exception.Message.ShouldBe(
            "A role assignment is written below Build. Move this line above Build.");
    }

    // guards #97 two-programs-with-one-name
    [Fact(DisplayName = "Cohesion Test [Fabric] - Declare: Should refuse program name already used")]
    public void Declare_ProgramNameAlreadyUsed_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        AddProgram(app, "reports");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestStores.Add<Projects.Store>("reports"));

        // Assert
        exception.Message.ShouldBe(
            "'reports' is already the name of Testing.Programs/programs. Two programs of one application cannot "
            + "share a name: their workloads, DNS names and telemetry would collide. Give this one another name.");
    }

    // guards #171 hub-and-its-database-with-one-name
    [Fact(DisplayName = "Cohesion Test [Fabric] - Declare: Should refuse composite and program share name")]
    public void Declare_CompositeAndProgramShareName_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var database = app.TestStores.Add<Projects.Store>("identity");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestReferences.Add("identity", new() { Database = database }));

        // Assert
        exception.Message.ShouldBe(
            "'identity' is already the name of Testing.Stores/stores. Two programs of one application cannot share "
            + "a name: their workloads, DNS names and telemetry would collide. Give this one another name.");
    }

    // guards #180 two-builders-keep-their-own-declarations
    [Fact(DisplayName = "Cohesion Test [Fabric] - Declare: Should keep separate registrations for separate builders")]
    public void Declare_SeparateBuilders_ShouldKeepSeparateRegistrations()
    {
        // Arrange
        var orders = CreateApp("orders");
        var networking = CreateApp("networking");

        // Act
        AddProgram(orders, "orders-api");
        networking.Networking.AddEgressGateway("egress");

        // Assert
        var ordersDeclarations = DeclaredApplication.Capture(orders);
        var networkingDeclarations = DeclaredApplication.Capture(networking);
        ordersDeclarations.Count.ShouldBe(1);
        networkingDeclarations.Count.ShouldBe(1);
        ordersDeclarations.Describe("orders-api").ShouldContain("Testing.Programs/programs/orders-api", Case.Sensitive);
        networkingDeclarations.Describe("egress").ShouldContain("Cohesion.Networking/egressGateways/egress", Case.Sensitive);
    }
}
