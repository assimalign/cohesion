using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager
{
    public delegate Task<ResourceActionResult> ResourceActionCallback(
        ResourceActionContext context,
        CancellationToken cancellationToken = default);
}
