using System;
using System.Collections.Generic;
using System.Threading;

using Shouldly;
using Xunit;

using Variables = Assimalign.Cohesion.AppEnvironment.Variables;

namespace Assimalign.Cohesion.Hosting.Agent.Tests;

public class KernelAgentTests
{
    [Fact(DisplayName = "Cohesion Test [Hosting.Agent] - ReadEnvironment: Should ignore other variables for a plain program")]
    public void ReadEnvironment_WithoutEndpoint_ShouldLeaveContractUnset()
    {
        // Arrange
        Dictionary<string, string> variables = CreateManagedVariables();
        variables.Remove(Variables.ControlPlaneEndpoint);
        using var scope = AppEnvironment.Enter(AppEnvironmentScope.Create(variables, CancellationToken.None));

        // Act
        IProgramRuntime runtime = KernelAgent.ReadEnvironment();

        // Assert
        runtime.IsManaged.ShouldBeFalse();
        runtime.ControlPlaneEndpoint.ShouldBeNull();
        runtime.Resource.ShouldBeNull();
        runtime.BootstrapTokenPath.ShouldBeNull();
        runtime.TrustBundlePath.ShouldBeNull();
        runtime.Platform.ShouldBeNull();
        runtime.Tier.ShouldBeNull();
        runtime.Revision.ShouldBeNull();
        runtime.Application.ShouldBeNull();
        runtime.Environment.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Hosting.Agent] - ReadEnvironment: Should capture every managed value")]
    public void ReadEnvironment_WithEndpoint_ShouldCaptureManagedContract()
    {
        // Arrange
        Dictionary<string, string> variables = CreateManagedVariables();
        using var scope = AppEnvironment.Enter(AppEnvironmentScope.Create(variables, CancellationToken.None));

        // Act
        IProgramRuntime runtime = KernelAgent.ReadEnvironment();

        // Assert
        runtime.IsManaged.ShouldBeTrue();
        runtime.ControlPlaneEndpoint.ShouldBe(new Uri(variables[Variables.ControlPlaneEndpoint]));
        runtime.Resource.ShouldBe(variables[Variables.Resource]);
        runtime.BootstrapTokenPath.ShouldBe(variables[Variables.BootstrapTokenPath]);
        runtime.TrustBundlePath.ShouldBe(variables[Variables.TrustBundlePath]);
        runtime.Platform.ShouldBe(variables[Variables.Platform]);
        runtime.Tier.ShouldBe(variables[Variables.Tier]);
        runtime.Revision.ShouldBe(variables[Variables.Revision]);
        runtime.Application.ShouldBe(variables[Variables.Application]);
        runtime.Environment.ShouldBe(variables[Variables.Environment]);
    }

    [Theory(DisplayName = "Cohesion Test [Hosting.Agent] - ReadEnvironment: Should reject a malformed endpoint")]
    [InlineData("")]
    [InlineData("control/instance")]
    [InlineData("/control/instance")]
    public void ReadEnvironment_WithMalformedEndpoint_ShouldIdentifyVariable(string endpoint)
    {
        // Arrange
        Dictionary<string, string> variables = CreateManagedVariables();
        variables[Variables.ControlPlaneEndpoint] = endpoint;
        using var scope = AppEnvironment.Enter(AppEnvironmentScope.Create(variables, CancellationToken.None));

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => KernelAgent.ReadEnvironment());

        // Assert
        failure.Message.ShouldBe($"The '{Variables.ControlPlaneEndpoint}' variable must contain an absolute control-plane URI.");
    }

    [Theory(DisplayName = "Cohesion Test [Hosting.Agent] - ReadEnvironment: Should reject a missing or blank resource identifier")]
    [InlineData(null)]
    [InlineData(" ")]
    public void ReadEnvironment_WithoutResourceIdentifier_ShouldIdentifyVariable(string? resource)
    {
        // Arrange
        Dictionary<string, string> variables = CreateManagedVariables();
        variables.Remove(Variables.Resource);
        if (resource is not null)
        {
            variables.Add(Variables.Resource, resource);
        }
        using var scope = AppEnvironment.Enter(AppEnvironmentScope.Create(variables, CancellationToken.None));

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => KernelAgent.ReadEnvironment());

        // Assert
        failure.Message.ShouldBe($"A managed program requires a resource identifier in the '{Variables.Resource}' variable.");
    }

    [Theory(DisplayName = "Cohesion Test [Hosting.Agent] - StartConnection: Should invoke the seam only for a managed program")]
    [InlineData(true)]
    [InlineData(false)]
    public void StartConnection_ForProgram_ShouldInvokeOnlyWhenManaged(bool managed)
    {
        // Arrange
        Dictionary<string, string> variables = managed ? CreateManagedVariables() : new();
        using var scope = AppEnvironment.Enter(AppEnvironmentScope.Create(variables, CancellationToken.None));
        KernelAgent agent = KernelAgent.ReadEnvironment();
        var connection = new RecordingConnection();

        // Act
        agent.StartConnection(connection);

        // Assert
        connection.Runtimes.Count.ShouldBe(managed ? 1 : 0);
        if (managed)
        {
            connection.Runtimes[0].ShouldBeSameAs(agent);
        }
    }

    private static Dictionary<string, string> CreateManagedVariables() => new()
    {
        [Variables.ControlPlaneEndpoint] = "https://control.example.test:8443/instances",
        [Variables.BootstrapTokenPath] = "/run/credentials/bootstrap",
        [Variables.TrustBundlePath] = "/run/credentials/trust.pem",
        [Variables.Resource] = "Cohesion.Web/applications/orders",
        [Variables.Platform] = "inprocess",
        [Variables.Tier] = "api",
        [Variables.Revision] = "rev-4",
        [Variables.Application] = "orders",
        [Variables.Environment] = "Development",
    };

    private sealed class RecordingConnection : IControlPlaneConnection
    {
        public List<IProgramRuntime> Runtimes { get; } = [];

        public void BeginConnect(IProgramRuntime runtime) => Runtimes.Add(runtime);
    }
}
