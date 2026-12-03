using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public sealed class IdentityManager
{
    private readonly IApplicationBuilder _builder;

    internal IdentityManager(IApplicationBuilder builder)
    {
        _builder = builder;
    }


    public void AddRoleDefinition(string name)
    {

    }
}
