using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Serialization;

[AttributeUsage(AttributeTargets.Class)]
public sealed class ResourceModelConverterAttribute<TConverter> : Attribute where TConverter : ResourceModelConverter
{
    public ResourceModelConverterAttribute()
    {

    }
}
