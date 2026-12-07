using System;

using Assimalign.Cohesion.Fabric.Application.Hosting;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Networking.ResourceManager.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Networking.ResourceManager.Tests;

public sealed class GatewayDeclarationTests
{
    // guards #46 listener-port-out-of-range
    [Fact(DisplayName = "Cohesion Test [Networking] - SetPort: Should refuse listener port out of range")]
    public void SetPort_ListenerPortOutOfRange_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddGateway("public", new()
            {
                Listeners = new() { ["https"] = new() { Port = 70000 } },
            }));

        // Assert
        exception.Message.ShouldBe("Port = 70000 is not a port number. Write a number from 1 to 65535.");
    }

    // guards #47 gateway-without-a-listener
    [Fact(DisplayName = "Cohesion Test [Networking] - AddGateway: Should refuse no listeners")]
    public void AddGateway_NoListeners_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddGateway("public", new()
            {
                Listeners = new(),
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': a gateway needs a listener. Write Listeners = new() { [\"https\"] = new() { Port = 443 } }.");
    }

    // guards #121 two-listeners-on-one-port
    [Fact(DisplayName = "Cohesion Test [Networking] - AddGateway: Should refuse two listeners on one port")]
    public void AddGateway_TwoListenersOnOnePort_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddGateway("edge", new()
            {
                Listeners = new() { ["https"] = new() { Port = 443 }, ["http"] = new() { Port = 443 } },
            }));

        // Assert
        exception.Message.ShouldBe(
            "'edge': listeners 'https' and 'http' both take port 443 for the same host. A port and a host is one "
            + "listener: change one Port, or give each listener its own Host.");
    }

    private static FabricApplicationBuilder CreateApp(string name = "reports")
        => FabricApplication.CreateBuilder(name, AuthoringTestPlatform.Local);
}
