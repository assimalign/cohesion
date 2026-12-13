using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestPlatform : IResourcePlatform
{
    internal TestPlatform(params IResourceProvider[] providers)
    {
        Providers = providers;
    }

    public PlatformName Name => "test";

    public IReadOnlyList<IResourceProvider> Providers { get; }
}
