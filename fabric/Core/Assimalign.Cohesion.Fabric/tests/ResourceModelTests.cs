using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceModelTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - GetApplyOrder: Should refuse an absent dependency endpoint")]
    public void GetApplyOrder_WithMissingEndpoint_ShouldRefuseModel()
    {
        // Arrange
        var resource = new TestResource("resource");
        var missing = new ResourceId("missing", resource.Category);
        var model = new ResourceModel(new TenantInfo("tenant"), new ApplicationInfo("application"),
            [new ResourceModelEntry(resource, [missing])]);

        // Act
        var exception = Should.Throw<ArgumentException>(() => model.GetApplyOrder());

        // Assert
        exception.Message.ShouldContain(resource.Id.Value);
        exception.Message.ShouldContain(missing.Value);
    }
}
