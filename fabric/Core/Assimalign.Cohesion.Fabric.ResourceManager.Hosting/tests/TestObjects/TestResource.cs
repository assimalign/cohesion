using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestResource : Resource
{
    internal static ResourceCategory Owners { get; } = new("tests", "owner");
    internal static ResourceCategory Children { get; } = new("tests", "child");

    internal TestResource(ResourceName name, ResourceCategory? category = null)
    {
        Name = name;
        Category = category ?? Owners;
    }

    public override ResourceName Name { get; }
    public override ResourceCategory Category { get; }

    internal bool Invalid { get; init; }

    internal string? InvalidPath { get; init; }

    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn) => new Definition(this, dependsOn);

    private sealed class Definition : ResourceDefinition
    {
        private readonly TestResource _resource;

        internal Definition(TestResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
        {
            _resource = resource;
        }

        public override System.Threading.Tasks.ValueTask ValidateAsync(ResourceValidationContext context,
            System.Threading.CancellationToken cancellationToken = default)
        {
            if (_resource.Invalid)
            {
                context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "TestInvalid", "invalid", _resource.InvalidPath));
            }
            return default;
        }
    }
}
