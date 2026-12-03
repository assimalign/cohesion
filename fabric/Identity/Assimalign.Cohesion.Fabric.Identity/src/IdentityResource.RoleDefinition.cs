using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public sealed class IdentityRoleDefinitionResource : RoleDefinition, IResource
{

    public IdentityRoleDefinitionResource()
    {

    }


    public ResourceId Id => throw new NotImplementedException();

    public ResourceName Name => throw new NotImplementedException();

    public ResourceCategory Category => throw new NotImplementedException();

    public ResourceTenantInfo Tenant => throw new NotImplementedException();

    public ResourceApplicationInfo Application => throw new NotImplementedException();

    public IResourceBindingCollection Bindings => throw new NotImplementedException();
}
