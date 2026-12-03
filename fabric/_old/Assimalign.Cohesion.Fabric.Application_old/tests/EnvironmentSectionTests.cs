using System;
using System.Buffers;
using System.Text.Json;

using Assimalign.Cohesion.Fabric.Hosting;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class EnvironmentSectionTests
{
    // guards #14 application-references-itself
    [Fact(DisplayName = "Cohesion Test [Fabric] - Application: Should refuse self reference")]
    public void Application_SelfReference_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp("orders");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Environment.Application("orders", localStandIn: Projects.OrdersAppHost));

        // Assert
        exception.Message.ShouldBe(
            "Application 'orders' cannot reference itself. Its own resources are the values Add returned.");
    }

    // guards #15 application-referenced-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - Application: Should refuse duplicate reference")]
    public void Application_DuplicateReference_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        app.Environment.Application("users", localStandIn: Projects.UsersAppHost);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Environment.Application("users", localStandIn: Projects.UsersAppHost));

        // Assert
        exception.Message.ShouldBe(
            "Application 'users' is referenced twice. Keep the first statement in a variable and use it again.");
    }

    // guards #81 null-stand-in
    [Fact(DisplayName = "Cohesion Test [Fabric] - Application: Should refuse null stand in")]
    public void Application_NullStandIn_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Environment.Application("users", localStandIn: null!));

        // Assert
        exception.Message.ShouldBe(
            "Application 'users' has no stand-in: localStandIn is null. Write localStandIn: Projects.<its AppHost "
            + "project>.");
    }

    // guards #91 one-stand-in-for-two-applications
    [Fact(DisplayName = "Cohesion Test [Fabric] - Application: Should refuse stand in already used")]
    public void Application_StandInAlreadyUsed_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        app.Environment.Application("users", localStandIn: Projects.UsersAppHost);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Environment.Application("orders", localStandIn: Projects.UsersAppHost));

        // Assert
        exception.Message.ShouldBe(
            "This AppHost project is already the stand-in of 'users', so it cannot be the stand-in of 'orders' too. "
            + "Each application has its own AppHost: write the project that declares 'orders'.");
    }

    // guards #92 parameter-name-with-a-space
    [Fact(DisplayName = "Cohesion Test [Fabric] - Parameter: Should refuse name contains space")]
    public void Parameter_NameContainsSpace_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Environment.Parameter("public host"));

        // Assert
        exception.Message.ShouldBe(
            "'public host' is not a parameter name. Write letters, digits, '-', '_' and '.', starting with a "
            + "letter, for example \"publicHost\".");
    }

    // guards #93 one-name-for-a-secret-and-a-parameter
    [Fact(DisplayName = "Cohesion Test [Fabric] - Parameter: Should refuse name belongs to secret")]
    public void Parameter_NameBelongsToSecret_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        app.Environment.Secret("signingKey");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Environment.Parameter("signingKey"));

        // Assert
        exception.Message.ShouldBe(
            "'signingKey' is already a secret of this AppHost, so it cannot be a parameter too: an environment "
            + "holds one value under one name. Give one of the two another name.");
    }

    // guards #181 get-declares-nothing
    [Fact(DisplayName = "Cohesion Test [Fabric] - Get: Should leave declaration count unchanged for referenced application")]
    public void Get_ReferencedApplication_ShouldLeaveDeclarationCountUnchanged()
    {
        // Arrange
        var orders = CreateApp("orders");
        AddProgram(orders, "orders-api");
        var networking = orders.Environment.Application("networking", localStandIn: Projects.NetworkingAppHost);

        // Act
        networking.Networking.GetGateway("public");

        // Assert
        DeclaredApplication.Capture(orders).Count.ShouldBe(1);
    }

    // guards #182 reference-into-another-application-names-it
    [Fact(DisplayName = "Cohesion Test [Fabric] - Get: Should qualify reference with application name for referenced application")]
    public void Get_ReferencedApplication_ShouldQualifyReferenceWithApplicationName()
    {
        // Arrange
        var orders = CreateApp("orders");
        var networking = orders.Environment.Application("networking", localStandIn: Projects.NetworkingAppHost);

        // Act
        var gateway = networking.Networking.GetGateway("public");

        // Assert
        ((IFabricDeclarationReference)gateway.Address).Reference.Target.ShouldBe("networking/Cohesion.Networking/gateways/public");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - FabricRef: Should preserve environment value names")]
    [InlineData(false, "Cohesion.Environments/parameters/checkout_Upstream.v2")]
    [InlineData(true, "Cohesion.Environments/secrets/checkout_Upstream.v2")]
    public void WriteTo_EnvironmentValue_ShouldPreserveName(bool isSecret, string target)
    {
        // Arrange
        var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("test", "Test"));
        var reference = isSecret
            ? ((IFabricDeclaredValue<string>)(SettingValue)app.Environment.Secret("checkout_Upstream.v2")).Value.Ref!
            : ((IFabricDeclarationReference)app.Environment.Parameter("checkout_Upstream.v2")).Reference;
        var bytes = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(bytes);

        // Act
        reference.WriteTo(writer);
        writer.Flush();
        using var document = JsonDocument.Parse(bytes.WrittenMemory);

        // Assert
        document.RootElement.GetProperty("$ref").GetString().ShouldBe(target);
        FabricReference.TryRead(document.RootElement, out var read).ShouldBeTrue();
        read.ShouldBe(reference);
        ResourceName.TryCreate("checkout_Upstream.v2", out _).ShouldBeFalse();
    }
}
