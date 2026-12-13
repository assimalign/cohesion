using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Web.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class WebResourceJsonConverter : ResourceJsonConverter<WebResource>
{
    public override ResourceCategory Category => ResourceCategory.WebApp;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, WebResource resource, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize(ref reader, WebResourceJsonContext.Default.WebData)!;
        var properties = resource.Properties!;
        properties.Program = data.Program ?? new();
        foreach (var origin in data.Cors?.AllowedOrigins ?? [])
        {
            properties.Cors.AllowedOrigins.Add(origin);
        }
        properties.UpstreamUrl = data.UpstreamUrl;
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, WebResource resource, JsonSerializerOptions options)
    {
        WebResourceProperties properties = resource.Properties!;

        var program = properties.Program;
        if (string.IsNullOrWhiteSpace(program?.Image) && program?.Image is not null)
        {
            program = program with { Image = null };
        }

        JsonSerializer.Serialize(
            writer, 
            new WebData(new CorsData(
                [.. properties.Cors.AllowedOrigins]), 
                properties.UpstreamUrl, program),
            WebResourceJsonContext.Default.WebData);
    }

    protected override WebResource CreateResource(ResourceName name)
    {
        return new WebResource(name);
    }
}

internal sealed record WebData(CorsData? Cors, ResourceValue<Uri>? UpstreamUrl, ProgramInfo? Program);
internal sealed record CorsData(string[]? AllowedOrigins);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, Converters = [typeof(ResourceValueJsonConverter<Uri>)], PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(WebData))]
[JsonSerializable(typeof(Uri))]
internal partial class WebResourceJsonContext : JsonSerializerContext { }
