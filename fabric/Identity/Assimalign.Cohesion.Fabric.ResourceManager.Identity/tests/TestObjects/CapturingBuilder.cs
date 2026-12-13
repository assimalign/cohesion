using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Tests.TestObjects;

internal sealed class CapturingBuilder : IResourceManagerBuilder
{
    internal List<IResourceProvider> Providers { get; } = [];

    public IResourceManagerBuilder UseTenant(TenantName tenant) => throw new NotSupportedException();

    public IResourceManagerBuilder UseActions(Action<IResourceManagerPipeline> configure) => throw new NotSupportedException();

    public IResourceManagerBuilder AddProvider(IResourceProvider provider)
    {
        Providers.Add(provider);
        return this;
    }

    public IResourceManagerBuilder AddProvider(Func<IResourceManagerContext, IResourceProvider> configure)
        => throw new NotSupportedException();

    internal IResourceAccessProvider? AccessProvider { get; private set; }

    public IResourceManagerBuilder AddPlatform(IResourcePlatform platform) => throw new NotSupportedException();

    public IResourceManagerBuilder AddAccessProvider(IResourceAccessProvider provider)
    {
        AccessProvider = provider;
        return this;
    }

    internal ResourcePatchOptions PatchOptions { get; } = new();

    public IResourceManagerBuilder AddPatchContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties>(
        ResourceCategory category, Action<ResourcePatchContract<TProperties>>? configure = null)
        where TProperties : ResourceProperties
    {
        PatchOptions.Add(category, configure);
        return this;
    }

    public IResourceManager Build() => throw new NotSupportedException();
}
