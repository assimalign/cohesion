using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public partial struct TenantId
{




    public static TenantId FromName(TenantName name)
    {
        return new TenantId(GuidExtension.AsDeterministicGuid(name));
    }
}
