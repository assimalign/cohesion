using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public partial struct ResourceId
{
    public ResourceId(TenantName tenantName, ApplicationName applicationName, ResourceName resourceName)
    {

    }



    private ResourceId(string value)
    {
        Value = value;
    }
}
