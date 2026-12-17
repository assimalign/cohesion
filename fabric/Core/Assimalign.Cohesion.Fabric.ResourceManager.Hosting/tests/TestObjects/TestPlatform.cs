using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestPlatform : IResourceManagerPlatform, IDisposable
{
    internal TestPlatform(params IResourceManagerProvider[] providers)
    {
        Providers = providers;
    }

    public PlatformName Name { get; init; } = "test";

    public IReadOnlyList<IResourceManagerProvider> Providers { get; }

    internal Action? Disposing { get; init; }

    public void Dispose() => Disposing?.Invoke();
}
