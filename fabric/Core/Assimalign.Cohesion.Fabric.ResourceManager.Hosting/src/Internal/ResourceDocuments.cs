using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Store;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal static class ResourceDocuments
{
    internal static async Task<byte[]> WriteAsync(ResourceModel model, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model, cancellationToken).ConfigureAwait(false);
        return stream.ToArray();
    }

    internal static async Task<byte[]> WriteAsync(Resource resource, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceAsync(stream, resource, cancellationToken).ConfigureAwait(false);
        return stream.ToArray();
    }

    internal static async Task<ResourceModel> ReadAsync(ResourceManagerSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new MemoryStream(snapshot.Manifest.ToArray(), false);
            var model = await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream, cancellationToken).ConfigureAwait(false);
            var declared = new HashSet<ResourceId>();
            if (!model.Scope.Equals(snapshot.Scope) || model.Definitions.Any(entry => !declared.Add(entry.Resource.Id)) ||
                snapshot.Resources.Any(item => item.Owner is null && !declared.Contains(item.Id)))
            {
                throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid);
            }
            return model;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException or NotSupportedException or JsonException)
        {
            throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid, exception);
        }
    }

    internal static async Task<Resource> ReadAsync(ResourceScope scope, DeployedResource deployed, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new MemoryStream(deployed.Document.ToArray(), false);
            var resource = await ResourceModelSerializer.Default.DeserializeResourceAsync<Resource>(stream, cancellationToken).ConfigureAwait(false);
            if (resource.Id != deployed.Id)
            {
                throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid);
            }
            resource.RefreshProperties(new ResourceAddress(scope, deployed.Id));
            return resource;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException or NotSupportedException or JsonException)
        {
            throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid, exception);
        }
    }
}
