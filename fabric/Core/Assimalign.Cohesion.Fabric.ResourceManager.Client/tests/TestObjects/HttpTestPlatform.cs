using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests.TestObjects;

internal sealed class HttpTestPlatform : IResourceManagerPlatform
{
    internal HttpTestPlatform(params IResourceManagerProvider[] providers)
    {
        Providers = providers;
    }

    public PlatformName Name { get; } = "test";

    public IReadOnlyList<IResourceManagerProvider> Providers { get; }
}
