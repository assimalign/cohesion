using System.Linq;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests.TestObjects;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class HttpPathResource(ResourceName name, ResourceCategory? category = null) : Resource(name, category ?? PathCategory)
{
    internal const string Unicode = "é雪🚀";
    internal static string PermittedCharacters { get; } = new(Enumerable.Range(0, 128).Select(static value => (char)value)
        .Where(static value => value is not ('/' or ' ' or '\t' or '\r' or '\n' or '\0' or '#' or '?')).ToArray());
    internal static ResourceCategory AllCharactersCategory { get; } = new("all" + PermittedCharacters + Unicode, "item");
    internal static ResourceCategory PathCategory { get; } = new("path-tests%é雪", "item");
}

internal class HttpPathResourceJsonConverter : ResourceJsonConverter<HttpPathResource>
{
    public override ResourceCategory Category => HttpPathResource.PathCategory;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, HttpPathResource resource, JsonSerializerOptions options)
    {
        if (!reader.TrySkip())
        {
            throw new JsonException();
        }
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, HttpPathResource resource, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    protected override HttpPathResource CreateResource(ResourceName name) => new(name, Category);
}

internal sealed class AllCharactersHttpPathResourceJsonConverter : HttpPathResourceJsonConverter
{
    public override ResourceCategory Category => HttpPathResource.AllCharactersCategory;
}
