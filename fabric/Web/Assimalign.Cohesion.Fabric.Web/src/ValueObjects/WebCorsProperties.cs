using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// The cross-origin settings of a Web resource.
/// </summary>
public sealed class WebCorsProperties : IResourceModelWritableValue
{
    /// <summary>
    /// Gets the origins allowed to call the Web application. Each one is an absolute HTTP or HTTPS origin with a
    /// host and an optional port, which the Web resource's definition checks when the model is validated.
    /// </summary>
    public IList<string> AllowedOrigins { get; } = new List<string>();

    internal static WebCorsProperties Read(ResourceModelReader reader)
    {
        var result = new WebCorsProperties();
        if (reader.TryReadProperty("allowedOrigins", out var origins) && !origins.IsNull)
        {
            foreach (var origin in origins.ReadItems())
            {
                result.AllowedOrigins.Add(origin.ReadString());
            }
        }
        return result;
    }

    void IResourceModelWritableValue.Write(ResourceModelWriter writer) => Write(writer);

    internal void Write(ResourceModelWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("allowedOrigins");
        foreach (var origin in AllowedOrigins)
        {
            writer.WriteString(origin);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
