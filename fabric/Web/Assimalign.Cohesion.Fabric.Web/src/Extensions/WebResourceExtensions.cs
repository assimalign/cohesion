using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

using Assimalign.Cohesion.Fabric.Web;
using Assimalign.Cohesion.Fabric.Web.Internal;

public static class WebResourceExtensions
{
    extension(ResourceCategory)
    {
        public static ResourceCategory WebApp => new ResourceCategory("cohesion.web", "app");
    }


    extension(WebResource resource)
    {
        public IdentityResource Identity
        {
            get
            {
                IReadOnlyList<IResourceBinding> bindings = resource.Bindings;

                for (int i = 0; i < bindings.Count; i++)
                {
                    if (bindings[i] is WebResourceBinding<IdentityResource> identity)
                    {
                        return identity.Reference;
                    }
                }

                IdentityResource reference = new IdentityResource(resource.Name);

                resource.Bind(new WebResourceBinding<IdentityResource>(
                    reference, 
                    (context, instance) =>
                    {

                    }));

                return reference;
            }
        }
    }
}
