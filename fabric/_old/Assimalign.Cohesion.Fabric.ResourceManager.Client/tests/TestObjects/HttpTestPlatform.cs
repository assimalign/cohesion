using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests.TestObjects;

internal sealed class HttpTestPlatform : IResourcePlatform
{
    internal HttpTestPlatform(params IResourceProvider[] providers)
    {
        Providers = providers;
    }

    public PlatformName Name { get; } = "test";

    public IReadOnlyList<IResourceProvider> Providers { get; }
}
