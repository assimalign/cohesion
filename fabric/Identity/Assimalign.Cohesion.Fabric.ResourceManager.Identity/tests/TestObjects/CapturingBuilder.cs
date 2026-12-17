using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Tests.TestObjects;

internal sealed class CapturingBuilder : IResourceManagerApplicationBuilder
{
    internal List<IResourceManagerProvider> Providers { get; } = [];

    public IResourceManagerApplicationBuilder AddPlatform(Func<IResourceManagerApplicationContext, IResourceManagerPlatform> configure)
        => throw new NotSupportedException();

    public IResourceManagerApplicationBuilder AddProvider(IResourceManagerProvider provider)
    {
        Providers.Add(provider);
        return this;
    }

    public IResourceManagerApplicationBuilder AddProvider(Func<IResourceManagerApplicationContext, IResourceManagerProvider> configure)
        => throw new NotSupportedException();

    internal IResourceManagerAccessProvider? AccessProvider { get; private set; }

    public IResourceManagerApplicationBuilder AddPlatform(IResourceManagerPlatform platform) => throw new NotSupportedException();

    public IResourceManagerApplicationBuilder AddAccessProvider(IResourceManagerAccessProvider provider)
    {
        AccessProvider = provider;
        return this;
    }

    internal ResourcePatchOptions PatchOptions { get; } = new();

    public IResourceManagerApplicationBuilder AddPatchContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties>(
        ResourceCategory category, Action<ResourcePatchContract<TProperties>>? configure = null)
        where TProperties : ResourceProperties
    {
        PatchOptions.Add(category, configure);
        return this;
    }

    public IResourceManagerApplication Build() => throw new NotSupportedException();
}
