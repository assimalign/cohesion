using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public partial struct TenantName
{
    public TenantName(string value)
    {
        ArgumentNullException.ThrowIfNullOrEmpty(value);

        Value = value;
    }
}
