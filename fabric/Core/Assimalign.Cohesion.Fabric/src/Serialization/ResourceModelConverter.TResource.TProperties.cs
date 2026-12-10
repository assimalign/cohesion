using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Serialization;

public abstract class ResourceModelConverter<TResource, TProperties> : ResourceConverter<TResource>
where TResource : Resource<TProperties>
where TProperties : ResourceProperties
{
    public sealed override void Write(TResource resource, ResourceModelWriter writer)
    {
        writer.WriteString("id", resource.Id.Value);


        writer.WriteStartArray("bindings");

        foreach (var binding in resource.Bindings)
        {
            writer.WriteStartObject();
            writer.WriteString("resource", binding.Reference.Id.Value);

            switch (binding.Order)
            {
                case ResourceBindingOrder.ReferenceFirst:
                    break;
                case ResourceBindingOrder.OwnerFirst:
                    writer.WriteString("order", "ownerFirst");
                    break;
                default:
                    throw new InvalidOperationException(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            ErrorMessages.BindingDeploymentOrderInvalid,
                            binding.GetType().Name,
                            resource.Id));
            }
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        if (resource.Metadata.Count > 0)
        {
            writer.WriteStartObject("metadata");

            foreach (var (key, value) in resource.Metadata)
            {
                if (key.Length == 0)
                {
                    throw ResourceModelSerializer.Invalid(ErrorMessages.ModelMetadataKeyEmpty, "metadata");
                }
                if (value is null)
                {
                    throw ResourceModelSerializer.Invalid(ErrorMessages.ModelFieldInvalid, "metadata" + "." + key);
                }
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
        }

        writer.WriteStartObject("properties");

        WriteProperties(resource.Properties!, writer);

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    protected abstract void WriteProperties(TProperties resource, ResourceModelWriter writer);


    public override TResource Read(ResourceModelReader reader)
    {
        throw new NotImplementedException();
    }
}
