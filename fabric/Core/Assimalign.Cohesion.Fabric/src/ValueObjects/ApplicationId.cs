using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public partial struct ApplicationId
{
    public ApplicationId(ApplicationName name)
    {
        Value = Guid.AsDeterministicGuid(name);
    }

    public ApplicationId(Guid value)
    {
        Value = value;
    }


    public static ApplicationId FromName(ApplicationName name)
    {
        return new ApplicationId(Guid.AsDeterministicGuid(name));
    }


}
