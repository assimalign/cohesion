using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public abstract class ProgramResourceIdentity : IIdentityResource
{
    public ResourceName Name => throw new NotImplementedException();

    public ResourceCategory Category => throw new NotImplementedException();

    public IResourceBindingCollection Bindings => throw new NotImplementedException();
}
