using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public abstract class ProgramResource : IResource
{
    protected ProgramResource()
    {
        IdentityResourceBinding.Create<ProgramResource>(resource =>
        {
            resource.CA
        });
    }

    public abstract ResourceName Name { get; }
    public abstract ResourceCategory Category { get; }
    public Identity Identity => Bindings
        .OfType<IdentityResourceBinding>()
        .First()
        .Bounded
        .Identity;

    public IResourceBindingCollection Bindings => throw new NotImplementedException();
}
