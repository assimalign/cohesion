using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Serialization.Json;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class ResourceJsonConverterAttribute<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TConverter, TResource> : JsonConverterAttribute
    where TConverter : ResourceJsonConverter<TResource>, new()
    where TResource : Resource
{
    public ResourceJsonConverterAttribute() 
        : base(typeof(TConverter)) { }

    public override JsonConverter? CreateConverter(Type typeToConvert)
    {
        return new TConverter();
    }
}
