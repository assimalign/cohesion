using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Store;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class FileResourceManagerStore : IResourceManagerStore
{
    private readonly string _directory;
    private readonly string _state;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    internal FileResourceManagerStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Directory.CreateDirectory(directory).FullName;
        _state = Directory.CreateDirectory(Path.Combine(_directory, ".state")).FullName;
    }

    public ValueTask<IAsyncDisposable> AcquireWriterAsync(ResourceScope scope, CancellationToken cancellationToken = default)
        => LockAsync(scope, "writer", cancellationToken);

    public async ValueTask<long> GetLastRevisionAsync(ResourceScope scope, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(scope, cancellationToken).ConfigureAwait(false);
        return current?.Revision ?? await ReadTombstoneAsync(scope, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<ResourceManagerSnapshot?> GetAsync(ResourceScope scope, CancellationToken cancellationToken = default)
        => ReadAsync(PathFor(scope), cancellationToken);

    public async ValueTask<IReadOnlyList<ResourceManagerSnapshot>> ListAsync(TenantId tenant, CancellationToken cancellationToken = default)
    {
        var snapshots = new List<ResourceManagerSnapshot>();
        foreach (var path in Directory.EnumerateFiles(_directory, "scope-*.json"))
        {
            var snapshot = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            if (snapshot is not null && ResourceManagerOperations.TenantOf(snapshot.Scope) == tenant)
            {
                snapshots.Add(snapshot);
            }
        }
        return snapshots;
    }

    public async ValueTask<bool> TryCommitAsync(ResourceManagerSnapshot snapshot, long expectedRevision, CancellationToken cancellationToken = default)
    {
        await using var lease = await LockAsync(snapshot.Scope, "commit", cancellationToken).ConfigureAwait(false);
        var previous = await GetAsync(snapshot.Scope, cancellationToken).ConfigureAwait(false);
        if ((previous?.Revision ?? 0) != expectedRevision)
        {
            return false;
        }
        if (previous is not null && snapshot.Revision == expectedRevision)
        {
            snapshot = previous with { PendingReleases = snapshot.PendingReleases };
        }
        else
        {
            var last = previous?.Revision ?? await ReadTombstoneAsync(snapshot.Scope, cancellationToken).ConfigureAwait(false);
            if (snapshot.Revision != checked(last + 1))
            {
                return false;
            }
        }

        var document = new SnapshotDocument(snapshot.Scope.GetPath(), snapshot.Revision, JsonElement.Parse(snapshot.Manifest.Span),
            snapshot.Resources.Select(ToDocument).ToArray(),
            snapshot.Outputs.Select(entry => new OutputDocument(entry.Key.Address.Resource, entry.Key.OutputName, entry.Value)).ToArray(),
            snapshot.PendingReleases.Select(ToDocument).ToArray());
        await WriteAsync(PathFor(snapshot.Scope), document, ResourceManagerJson.Default.SnapshotDocument, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private async ValueTask WriteAsync<T>(string target, T document, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(_directory, Path.GetRandomFileName());
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await JsonSerializer.SerializeAsync(stream, document, type, cancellationToken)
                    .ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception)
            {
                // Preserve the original write or move failure.
            }
            throw;
        }
    }

    public async ValueTask<bool> TryDeleteAsync(ResourceScope scope, long expectedRevision, CancellationToken cancellationToken = default)
    {
        await using var lease = await LockAsync(scope, "commit", cancellationToken).ConfigureAwait(false);
        var previous = await GetAsync(scope, cancellationToken).ConfigureAwait(false);
        if (previous?.Revision != expectedRevision)
        {
            return false;
        }
        // Write the high-water mark first. Until the snapshot is removed it remains authoritative.
        await WriteAsync(StatePath(scope, "deleted"), new TombstoneDocument(scope.GetPath(), previous.Revision),
            ResourceManagerJson.Default.TombstoneDocument, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(PathFor(scope));
        return true;
    }

    // A writer lease spans provider calls. The shorter commit lease also protects direct store users.
    private ValueTask<IAsyncDisposable> LockAsync(ResourceScope scope, string kind, CancellationToken cancellationToken)
    {
        var path = StatePath(scope, kind);
        var gate = _gates.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        return ScopeWriter.AcquireAsync(gate, path, cancellationToken);
    }

    private static string Key(ResourceScope scope)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope.GetPath())));

    private string PathFor(ResourceScope scope) => Path.Combine(_directory, $"scope-{Key(scope)}.json");

    private string StatePath(ResourceScope scope, string kind) => Path.Combine(_state, $"{Key(scope)}.{kind}");

    private async ValueTask<long> ReadTombstoneAsync(ResourceScope scope, CancellationToken cancellationToken)
    {
        try
        {
            await using var file = new FileStream(StatePath(scope, "deleted"), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, true);
            var tombstone = await JsonSerializer.DeserializeAsync(file, ResourceManagerJson.Default.TombstoneDocument, cancellationToken)
                .ConfigureAwait(false);
            if (tombstone is null || tombstone.Scope != scope.GetPath() || tombstone.Revision < 1)
            {
                throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid);
            }
            return tombstone.Revision;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid, exception);
        }
    }

    private async ValueTask<ResourceManagerSnapshot?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        SnapshotDocument document;
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, true);
            document = await JsonSerializer.DeserializeAsync(file, ResourceManagerJson.Default.SnapshotDocument, cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid, exception);
        }

        if (document.Resources is null || document.PendingReleases is null || document.Outputs is null ||
            document.Manifest.ValueKind != JsonValueKind.Object ||
            !document.Manifest.TryGetProperty("scope", out var pathElement) || pathElement.ValueKind != JsonValueKind.String ||
            pathElement.GetString() != document.Scope || document.Revision < 1)
        {
            throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid);
        }
        if (!ResourceScope.TryParse(document.Scope, out var scope) || path != PathFor(scope))
        {
            throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid);
        }

        if (document.Resources.Concat(document.PendingReleases).Any(item => item is null ||
                item.Resource.ValueKind != JsonValueKind.Object || !Enum.IsDefined(item.State)) ||
            document.Resources.DistinctBy(item => item.Id).Count() != document.Resources.Length ||
            document.Outputs.Any(item => item is null) ||
            document.Outputs.DistinctBy(item => (item.Resource, item.Name)).Count() != document.Outputs.Length)
        {
            throw new InvalidDataException(ResourceManagerErrorMessages.SnapshotInvalid);
        }
        var resources = document.Resources.Select(FromDocument).ToArray();
        var pending = document.PendingReleases.Select(FromDocument).ToArray();
        foreach (var resource in resources.Concat(pending))
        {
            await ResourceDocuments.ReadAsync(scope, resource, cancellationToken).ConfigureAwait(false);
        }
        var outputs = document.Outputs.ToDictionary(
            item => new ResourceOutputReference(new ResourceAddress(scope, item.Resource), item.Name), item => item.Value);
        return new ResourceManagerSnapshot(scope, document.Revision, Encoding.UTF8.GetBytes(document.Manifest.GetRawText()), resources, outputs)
        {
            PendingReleases = pending
        };
    }

    private static ResourceDocument ToDocument(DeployedResource item)
        => new(item.Id, item.Owner, item.State, JsonElement.Parse(item.Document.Span));

    private static DeployedResource FromDocument(ResourceDocument item)
        => new(item.Id, item.Owner, item.State, Encoding.UTF8.GetBytes(item.Resource.GetRawText()));

    internal sealed record TombstoneDocument(string Scope, long Revision);

    internal sealed record SnapshotDocument(string Scope, long Revision, JsonElement Manifest, ResourceDocument[] Resources,
        OutputDocument[] Outputs, ResourceDocument[] PendingReleases);

    internal sealed record ResourceDocument(ResourceId Id, ResourceId? Owner, ProviderResourceReconcileState State, JsonElement Resource);

    internal sealed record OutputDocument(ResourceId Resource, string Name, string Value);
}
