using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public sealed class IdentityResourceBinding : IIdentityResourceBinding
{
    private readonly Action<IResource> _configure;
    private IdentityResourceBinding(Action<IResource> configure)
    {
        _configure = configure;
    }


    public IdentityAuthorizationResource Bounded => throw new NotImplementedException();
    IResource IResourceBinding.Bounded => Bounded;

    void IResourceBinding.Bind(IResource resource)
    {
        _configure.Invoke(resource);
    }

    public static IIdentityResourceBinding Create<TResource>(Action<TResource> configure) where TResource : IResource
    {
        ArgumentNullException.ThrowIfNull(configure);

        return new IdentityResourceBinding(resource =>
        {
            configure.Invoke((TResource)resource);
        });
    }
}
