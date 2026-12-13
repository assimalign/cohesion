using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests.TestObjects;

/// <summary>
/// A platform that supplies the providers a test hands it.
/// </summary>
internal sealed class TestPlatform : IResourcePlatform
{
    internal TestPlatform(params IResourceProvider[] providers)
    {
        Providers = providers;
    }

    public PlatformName Name => "test";

    public IReadOnlyList<IResourceProvider> Providers { get; }
}
