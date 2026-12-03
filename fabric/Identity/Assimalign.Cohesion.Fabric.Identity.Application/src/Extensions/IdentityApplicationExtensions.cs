using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public static class IdentityApplicationExtensions
{
    extension(IApplicationBuilder builder)
    {
        public IdentityManager Identity  
        {
            get
            {
                return new IdentityManager(builder);
            }
        }
    }
}
