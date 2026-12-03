using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Web;

public sealed class WebResource : IResource
{
    public WebResource(ResourceName name)
    {
        Name = name;
        Category = new ResourceCategory("Cohesion.Web", "App");
    }

    public ResourceName Name { get; }
    public ResourceCategory Category { get; }
    public WebResourceSettings Settings { get; }

    public IResourceBindingCollection Bindings => throw new NotImplementedException();
}
