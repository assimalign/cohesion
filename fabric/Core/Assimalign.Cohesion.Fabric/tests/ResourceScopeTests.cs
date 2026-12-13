using System;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceScopeTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceScope: Should reject an empty scope and clear both lookup results")]
    public void IsTenantAndIsApplication_WithEmptyScope_ShouldReturnFalse()
    {
        ResourceScope[] emptyScopes = [default, default(TenantId), default(ApplicationId)];

        foreach (var scope in emptyScopes)
        {
            scope.IsTenant(out var tenant).ShouldBeFalse();
            tenant.ShouldBe(default(TenantId));
            scope.IsApplication(out var application).ShouldBeFalse();
            application.ShouldBe(default(ApplicationId));
            Should.Throw<ArgumentException>(() => new ResourceModel(scope, []));
            Should.Throw<ArgumentException>(() => new ResourceModelBuilder(scope));
        }
    }
}
