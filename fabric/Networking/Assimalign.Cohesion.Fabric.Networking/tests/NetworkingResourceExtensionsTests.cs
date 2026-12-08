using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Networking.Tests;

public sealed class NetworkingResourceExtensionsTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ResourceCategory: Should name the four Networking categories")]
    public void Categories_ShouldBeInTheNetworkingNamespace()
    {
        // Act
        var categories = new[]
        {
            ResourceCategory.NetworkingExposure,
            ResourceCategory.NetworkingGateway,
            ResourceCategory.NetworkingEgressGateway,
            ResourceCategory.NetworkingEgressRule,
        };

        // Assert
        categories.ShouldAllBe(category => category.Namespace == "cohesion.networking");
        categories.Select(category => category.Type)
            .ShouldBe(["exposure", "gateway", "egressGateway", "egressRule"]);
        ResourceCategory.NetworkingGateway.ShouldBe(ResourceCategory.NetworkingGateway);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Networking] - ResourceId: Should give each Networking resource the ID it carries")]
    public void IdHelpers_ShouldMatchTheResources()
    {
        // Arrange
        var exposure = new ExposureResource("public");
        var gateway = new GatewayResource("shared");
        var egressGateway = new EgressGatewayResource("outbound");
        var egressRule = new EgressRuleResource("partners");

        // Act
        var exposureId = ResourceId.GetNetworkingExposureId("public");
        var gatewayId = ResourceId.GetNetworkingGatewayId("shared");
        var egressGatewayId = ResourceId.GetNetworkingEgressGatewayId("outbound");
        var egressRuleId = ResourceId.GetNetworkingEgressRuleId("partners");

        // Assert
        exposureId.ShouldBe(exposure.Id);
        gatewayId.ShouldBe(gateway.Id);
        egressGatewayId.ShouldBe(egressGateway.Id);
        egressRuleId.ShouldBe(egressRule.Id);
        gatewayId.Category.ShouldBe(ResourceCategory.NetworkingGateway);
        gatewayId.Name.ShouldBe(new ResourceName("shared"));
    }
}
