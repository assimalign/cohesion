using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public sealed class IdentityResourceModelBuilder
{
    private readonly ResourceModelBuilder _builder;

    public IdentityResourceModelBuilder(ResourceModelBuilder builder)
    {
        _builder = builder;
    }
}
