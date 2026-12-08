using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestPlatform : IResourceManagerPlatform
{
    internal TestPlatform(params IResourceManagerProvider[] providers)
    {
        Providers = providers;
    }

    public PlatformName Name => "test";

    public IReadOnlyList<IResourceManagerProvider> Providers { get; }
}
