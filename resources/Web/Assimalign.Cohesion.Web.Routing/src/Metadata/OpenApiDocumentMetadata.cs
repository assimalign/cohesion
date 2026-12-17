namespace Assimalign.Cohesion.Web.Routing.Metadata;

/// <summary>
/// Identifies a route that serves an OpenAPI document and specifies its serialization format.
/// </summary>
/// <remarks>
/// <c>MapOpenApi</c> attaches this immutable marker to the document route. Readers use
/// <see cref="IRouterRouteMetadataCollection.GetMetadata{TMetadata}"/> to distinguish it
/// from ordinary endpoints, including endpoints omitted from the API description.
/// The last marker on the route takes precedence.
/// </remarks>
public sealed class OpenApiDocumentMetadata
{
    private OpenApiDocumentMetadata(string format)
    {
        Format = format;
    }

    /// <summary>
    /// Gets the marker for a document served as JSON.
    /// </summary>
    public static OpenApiDocumentMetadata Json { get; } = new("json");

    /// <summary>
    /// Gets the marker for a document served as YAML.
    /// </summary>
    public static OpenApiDocumentMetadata Yaml { get; } = new("yaml");

    /// <summary>
    /// Gets the document format, either <c>json</c> or <c>yaml</c>.
    /// </summary>
    public string Format { get; }
}
