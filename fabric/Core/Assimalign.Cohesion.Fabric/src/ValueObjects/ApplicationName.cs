using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public partial struct ApplicationName
{

    public ApplicationName(string value)
    {
        ArgumentNullException.ThrowIfNullOrEmpty(value);

        Value = value;
    }
}
