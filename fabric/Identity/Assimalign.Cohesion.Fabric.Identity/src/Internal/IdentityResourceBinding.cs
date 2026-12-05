using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Internal;

internal class IdentityResourceBinding<T> : ResourceBinding<T> where T : IResource
{
    private readonly Action<IResourceModelContext, T> _configure;

    public IdentityResourceBinding(T reference, Action<IResourceModelContext, T> configure) : base(reference)
    {
        _configure = configure;
    }


    protected override void Configure(IResourceModelContext context)
    {
        _configure.Invoke(context, Reference);
    }
}
