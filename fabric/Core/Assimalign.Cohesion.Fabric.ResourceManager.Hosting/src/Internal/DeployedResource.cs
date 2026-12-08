using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// A resource as last applied: its definition, its plan, and the plan of each of its children, in child order.
/// </summary>
internal sealed record DeployedResource(ResourceDefinition Definition, ResourcePlan Plan, IReadOnlyList<ResourcePlan> ChildPlans)
{
    public IResource Resource => Definition.Resource;
}
