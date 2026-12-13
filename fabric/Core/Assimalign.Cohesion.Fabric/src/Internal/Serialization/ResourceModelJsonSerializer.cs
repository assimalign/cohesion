using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

using Assimalign.Cohesion.Fabric.Serialization;

internal sealed class ResourceModelJsonSerializer : ResourceModelSerializer
{
    private static ResourceModelJsonContext Context => ResourceModelJsonContext.Default;

    public override Task SerializeResourceModelAsync(Stream stream, ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        return JsonSerializer.SerializeAsync(stream, model, Context.ResourceModel, cancellationToken);
    }

    public override Task SerializeResourceAsync<TResource>(Stream stream, TResource resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return JsonSerializer.SerializeAsync(stream, resource, ResourceJsonConverters.Contract(resource.Id, Context.Options), cancellationToken);
    }

    public override async Task<ResourceModel> DeserializeResourceModelAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        return await JsonSerializer.DeserializeAsync(stream, Context.ResourceModel, cancellationToken).ConfigureAwait(false)
            ?? throw ResourceJsonFields.Invalid("scope");
    }

    public override async Task<TResource> DeserializeResourceAsync<TResource>(Stream stream, CancellationToken cancellationToken = default)
    {
        using var payload = await JsonDocument.ParseAsync(stream,
            new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken).ConfigureAwait(false);
        return ResourceJsonConverters.ReadResource(payload.RootElement, Context.Options) as TResource ?? throw ResourceJsonFields.Invalid("id");
    }
}
