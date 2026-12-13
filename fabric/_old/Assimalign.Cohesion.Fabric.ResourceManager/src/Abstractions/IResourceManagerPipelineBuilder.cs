using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

public interface IResourceManagerPipelineBuilder
{


    IResourceManagerPipelineBuilder UseAction(
        ResourceCategory category,
        Func<ResourceActionContext, ResourceActionResult> configure);

}
