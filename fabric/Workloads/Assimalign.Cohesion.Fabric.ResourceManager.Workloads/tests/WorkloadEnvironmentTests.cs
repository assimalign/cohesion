using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Workloads.Tests;

public sealed class WorkloadEnvironmentTests
{
    [Theory(DisplayName = "Cohesion Test [Workloads] - WorkloadEnvironment: Should set variables for the owning scope")]
    [InlineData(null, "tenants/contoso/providers/cohesion.workloads/workload/resources/jobs")]
    [InlineData("storefront", "tenants/contoso/applications/storefront/providers/cohesion.workloads/workload/resources/jobs")]
    public void Create_WithScopedWorkload_ShouldSetScopeVariables(string? application, string path)
    {
        // Arrange
        var tenant = new TenantId("contoso");
        ResourceScope scope = application is null ? tenant : new ApplicationId(tenant, new ApplicationName(application));
        var address = new ResourceAddress(scope, ResourceId.GetWorkloadId("jobs"));

        // Act
        var variables = WorkloadEnvironment.Create(address, "local", null, [], [], []);

        // Assert
        variables["COHESION_RESOURCE"].ShouldBe(path);
        variables["COHESION_PLATFORM"].ShouldBe("local");
        if (application is null)
        {
            variables.ContainsKey("COHESION_APPLICATION").ShouldBeFalse();
            variables.Count.ShouldBe(2);
        }
        else
        {
            variables["COHESION_APPLICATION"].ShouldBe(application);
            variables.Count.ShouldBe(3);
        }
    }
}
