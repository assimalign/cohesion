using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestResource : Resource
{
    internal static ResourceCategory Platforms { get; } = new("tests", "platform");
    internal static ResourceCategory Owners { get; } = new("tests", "owner");
    internal static ResourceCategory Children { get; } = new("tests", "child");

    internal TestResource(ResourceName name, ResourceCategory? category = null) : base(name, category ?? Owners)
    {
    }

    internal bool Invalid { get; init; }

    internal string? InvalidPath { get; init; }

    public override System.Threading.Tasks.ValueTask ValidateAsync(ResourceValidationContext context,
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (Invalid)
        {
            context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "TestInvalid", "invalid", InvalidPath));
        }
        return default;
    }
}
