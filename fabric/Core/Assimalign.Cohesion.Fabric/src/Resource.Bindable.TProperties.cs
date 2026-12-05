using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public abstract class BindableResource<TProperties> : BindableResource where TProperties : ResourceProperties
{
    public new TProperties Properties
    {
        get => (TProperties)base.Properties;
        set
        {
            if (value is not null)
            {
                base.Properties = value;
            }
        }
    }
}