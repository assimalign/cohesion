using System;

using Assimalign.Cohesion.Fabric.Application.Hosting;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.ResourceManager.Networking.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Networking.Tests;

public sealed class EgressRuleDeclarationTests
{
    // guards #48 egress-port-out-of-range
    [Fact(DisplayName = "Cohesion Test [Networking] - AddEgressRule: Should refuse port out of range")]
    public void AddEgressRule_PortOutOfRange_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var egress = app.Networking.AddEgressGateway("egress");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddEgressRule("out", new()
            {
                From = AddProgram(app),
                Through = egress,
                Host = "example.com",
                Port = 0,
            }));

        // Assert
        exception.Message.ShouldBe("'out': Port = 0 is not a port number. Write a number from 1 to 65535.");
    }

    private static FabricApplicationBuilder CreateApp(string name = "reports")
        => FabricApplication.CreateBuilder(name, AuthoringTestPlatform.Local);

    private static TestProgram AddProgram(FabricApplicationBuilder app, string name = "api")
        => app.TestPrograms.Add<Projects.Program>(name);
}
