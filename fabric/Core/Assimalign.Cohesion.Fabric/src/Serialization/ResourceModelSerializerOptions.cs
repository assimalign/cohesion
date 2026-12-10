using Assimalign.Cohesion.Fabric.Internal.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Configures converter registration and the reader and writer factories.
/// </summary>
public class ResourceModelSerializerOptions
{
    public ResourceModelSerializerOptions()
    {
        Converters = new List<ResourceModelConverter>();
    }

    /// <summary>
    /// Gets the resource converters registered in the options.
    /// </summary>
    public List<ResourceModelConverter> Converters { get; }

    /// <summary>
    /// Gets or sets the factory that reads the document's first token.
    /// </summary>
    public Func<Stream, ResourceModelReader> Reader { get; set; } = (stream) =>
    {
        return JsonResourceModelReader.Create(stream);
    };

    /// <summary>
    /// Gets or sets the factory that writes document tokens.
    /// </summary>
    public Func<Stream, ResourceModelWriter> Writer { get; set; } = (stream) =>
    {
        var writer = new Utf8JsonWriter(stream);

        return new JsonResourceModelWriter(writer);
    };
}
