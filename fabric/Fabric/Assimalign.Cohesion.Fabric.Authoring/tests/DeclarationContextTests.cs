using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Authoring.Tests;

public sealed class DeclarationContextTests
{
    // guards #56 resource-of-another-builder
    [Fact(DisplayName = "Cohesion Test [Fabric] - Subject: Should refuse program from another builder")]
    public void Subject_ProgramFromAnotherBuilder_ShouldRefuse()
    {
        // Arrange
        var reports = CreateApp("reports");
        var other = CreateApp("other");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            other.Networking.AddExposure("public", new() { Target = AddProgram(reports) }));

        // Assert
        exception.Message.ShouldBe(
            "'public': 'api' was declared by the builder of application 'reports', not by 'other'. Reference it as "
            + "another application's resource: app.Environment.Application(\"reports\", localStandIn: ...) and then "
            + "Get(\"api\").");
    }

    // guards #57 output-of-another-builder-in-settings
    [Fact(DisplayName = "Cohesion Test [Fabric] - Reference: Should refuse output from another builder")]
    public void Reference_OutputFromAnotherBuilder_ShouldRefuse()
    {
        // Arrange
        var reports = CreateApp("reports");
        var other = CreateApp("other");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            other.TestPrograms.Add<Projects.Program>("api", new()
            {
                Settings = new() { ["Peer:Url"] = AddProgram(reports).Url },
            }));

        // Assert
        exception.Message.ShouldBe(
            "'api': 'api' was declared by the builder of application 'reports', not by 'other'. Reference it as "
            + "another application's resource: app.Environment.Application(\"reports\", localStandIn: ...) and then "
            + "Get(\"api\").");
    }

    // guards #58 portable-exposure-of-a-kubernetes-only-target
    [Fact(DisplayName = "Cohesion Test [Fabric] - Subject: Should refuse portable exposure of scoped program")]
    public void Subject_PortableExposureOfScopedProgram_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var only = app.TestCluster.TestPrograms.Add<Projects.Program>("scoped-api");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new() { Target = only }));

        // Assert
        exception.Message.ShouldBe(
            "'public': 'scoped-api' exists on testcluster only, and this resource is declared for every platform. "
            + "Declare 'scoped-api' through app, or this one through app.TestCluster too.");
    }

    // guards #59 portable-setting-reads-a-kubernetes-only-output
    [Fact(DisplayName = "Cohesion Test [Fabric] - Reference: Should refuse portable setting reads scoped output")]
    public void Reference_PortableSettingReadsScopedOutput_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var only = app.TestCluster.TestPrograms.Add<Projects.Program>("scoped-api");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { Settings = new() { ["Peer:Url"] = only.Url } }));

        // Assert
        exception.Message.ShouldBe(
            "'api': 'scoped-api' exists on testcluster only, and this resource is declared for every platform. "
            + "Declare 'scoped-api' through app, or this one through app.TestCluster too.");
    }

    // guards #96 one-setting-under-two-spellings
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportSettings: Should refuse equivalent key spellings")]
    public void ReportSettings_EquivalentKeySpellings_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                Settings = new() { ["Feature:On"] = "true", ["Feature__On"] = "false" },
            }));

        // Assert
        exception.Message.ShouldBe(
            "'api': Settings has \"Feature:On\" and \"Feature__On\", which are one setting to the program: \"__\" reads "
            + "as \":\" and case does not count. Keep one.");
    }

    // guards #99 kubernetes-policy-on-an-inprocess-only-program
    [Fact(DisplayName = "Cohesion Test [Fabric] - Subject: Should refuse program from different platform")]
    public void Subject_ProgramFromDifferentPlatform_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var local = app.InProcess.TestPrograms.Add<Projects.Program>("local");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestCluster.TestReferences.Add("policy", new() { AppliesTo = local }));

        // Assert
        exception.Message.ShouldBe(
            "'policy': 'local' exists on inprocess only, and this resource is declared for testcluster only. "
            + "Declare 'local' through app, or through app.TestCluster.");
    }

    // guards #128 exposure-of-another-applications-program
    [Fact(DisplayName = "Cohesion Test [Fabric] - Subject: Should refuse exposure targets external program")]
    public void Subject_ExposureTargetsExternalProgram_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var users = app.Environment.Application("users", localStandIn: Projects.UsersAppHost);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("users-public", new() { Target = users.TestStores.Get("users-api") }));

        // Assert
        exception.Message.ShouldBe(
            "'users-public': Target = 'users-api' belongs to application 'users'. This file can read another "
            + "application's resource, and only its owner declares what acts on it: write this declaration in the "
            + "AppHost of 'users'.");
    }

    // guards #129 policy-on-another-applications-program
    [Fact(DisplayName = "Cohesion Test [Fabric] - Subject: Should refuse platform policy targets external program")]
    public void Subject_PlatformPolicyTargetsExternalProgram_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var users = app.Environment.Application("users", localStandIn: Projects.UsersAppHost);
        var subject = users.TestStores.Get("users-db");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestCluster.TestReferences.Add("policy", new() { AppliesTo = subject }));

        // Assert
        exception.Message.ShouldBe(
            "'policy': AppliesTo = 'users-db' belongs to application 'users'. This file can read another "
            + "application's resource, and only its owner declares what acts on it: write this declaration in the "
            + "AppHost of 'users'.");
    }

    // guards #168 every-platform-hub-on-a-kubernetes-only-database
    [Fact(DisplayName = "Cohesion Test [Fabric] - Reference: Should refuse portable declaration uses scoped store")]
    public void Reference_PortableDeclarationUsesScopedStore_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var only = app.TestCluster.TestStores.Add<Projects.Store>("identity-db");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestReferences.Add("identity", new() { Database = only }));

        // Assert
        exception.Message.ShouldBe(
            "'identity': 'identity-db' exists on testcluster only, and this resource is declared for every "
            + "platform. Declare 'identity-db' through app, or this one through app.TestCluster too.");
    }
}
