using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class TestResourceDefinition : ResourceDefinition
{
    internal TestResourceDefinition(IResource resource, IReadOnlyList<ResourceId> dependsOn)
        : base(resource, dependsOn)
    {
    }

    internal int ValidateCalls { get; private set; }

    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ValidateCalls++;
        return ValueTask.CompletedTask;
    }
}
