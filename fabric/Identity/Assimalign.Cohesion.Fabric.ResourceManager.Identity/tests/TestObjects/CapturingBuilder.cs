using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Tests.TestObjects;

internal sealed class CapturingBuilder : IResourceManagerBuilder
{
    internal List<IResourceManagerProvider> Providers { get; } = [];

    public IResourceManagerBuilder UseTenant(TenantName tenant) => throw new NotSupportedException();

    public IResourceManagerBuilder AddProvider(IResourceManagerProvider provider)
    {
        Providers.Add(provider);
        return this;
    }

    public IResourceManagerBuilder AddProvider(Func<IResourceManagerContext, IResourceManagerProvider> configure)
        => throw new NotSupportedException();

    internal IResourceAccessProvider? AccessProvider { get; private set; }

    public IResourceManagerBuilder AddPlatform(IResourceManagerPlatform platform) => throw new NotSupportedException();

    public IResourceManagerBuilder AddAccessProvider(IResourceAccessProvider provider)
    {
        AccessProvider = provider;
        return this;
    }

    internal List<ResourceCategory> ResourceTypes { get; } = [];

    public IResourceManagerBuilder AddResourceType<TResource>() where TResource : Resource, Serialization.IResourceReadable<TResource>
    {
        ResourceTypes.Add(TResource.Category);
        return this;
    }

    public IResourceManager Build() => throw new NotSupportedException();
}
