using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class DefinedTestResource(ResourceName name) : Resource(name, TestResource.TestCategory)
{
    internal int ValidateCalls { get; private set; }

    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ValidateCalls++;
        return ValueTask.CompletedTask;
    }
}
