using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Workloads.Tests;

public sealed class WorkloadsResourceExtensionsTests
{
    [Fact(DisplayName = "Cohesion Test [Workloads] - ResourceCategory: Should name the workload category cohesion.workloads/workload")]
    public void Workload_ShouldBeTheWorkloadCategory()
    {
        // Act
        var category = ResourceCategory.Workload;

        // Assert
        category.Namespace.ShouldBe("cohesion.workloads");
        category.Type.ShouldBe("workload");
        category.ShouldBe(ResourceCategory.Workload);
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - ResourceId: Should give a workload the ID its resource carries")]
    public void GetWorkloadId_ShouldMatchTheResource()
    {
        // Arrange
        var workload = new WorkloadResource("jobs");

        // Act
        var id = ResourceId.GetWorkloadId("jobs");

        // Assert
        id.ShouldBe(workload.Id);
        id.Name.ShouldBe(new ResourceName("jobs"));
        id.Category.ShouldBe(ResourceCategory.Workload);
    }
}
