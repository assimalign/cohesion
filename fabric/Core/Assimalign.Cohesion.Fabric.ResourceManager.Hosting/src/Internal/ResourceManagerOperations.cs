using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Actions;
using Assimalign.Cohesion.Fabric.ResourceManager.Store;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceManagerOperations
    : IResourceManagerOperations
{
    private static readonly AsyncLocal<ImmutableDictionary<IResourceManagerStore, ResourceScope>?> _writers = new();
    private readonly ResourceManagerApplicationContext _context;
    private readonly ResourceDeployment _deployment;
    private readonly string? _credential;

    internal ResourceManagerOperations(ResourceManagerApplicationContext context, ResourceDeployment deployment, string? credential)
    {
        _context = context;
        _deployment = deployment;
        _credential = credential;
    }

    internal ResourceManagerOperations AsCaller(string caller) => new(_context, _deployment, caller);

    public ValueTask<ResourceManagerResult<ResourceDeployResult>> DeployAsync(ResourceModel model, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        return WriteAsync<ResourceDeployResult>(model.Scope, null, ResourceManagerPermissions.Deploy, expectedRevision,
            current => _deployment.ApplyAsync(model, current, this, cancellationToken), cancellationToken, create: true);
    }

    public ValueTask<ResourceManagerResult<ResourceDeployResult>> DeleteAsync(ResourceScope scope, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
        => WriteAsync<ResourceDeployResult>(scope, null, ResourceManagerPermissions.Deploy, expectedRevision,
            current => _deployment.DeleteAsync(current!, cancellationToken), cancellationToken);

    public async ValueTask<ResourceManagerResult<IReadOnlyList<ResourceScopeSummary>>> ListScopesAsync(
        CancellationToken cancellationToken = default)
    {
        if (_context.AccessProvider is not null && _credential is null)
        {
            return CredentialRequired();
        }
        try
        {
            var visible = new List<ResourceScopeSummary>();
            foreach (var snapshot in await _context.Store.ListAsync(_context.Tenant, cancellationToken).ConfigureAwait(false))
            {
                if (await CheckAsync(snapshot.Scope, null, ResourceManagerPermissions.ReadScope, cancellationToken).ConfigureAwait(false) is null)
                {
                    await ResourceDocuments.ReadAsync(snapshot, cancellationToken).ConfigureAwait(false);
                    visible.Add(new ResourceScopeSummary(snapshot.Scope, snapshot.Revision));
                }
            }
            return visible;
        }
        catch (Exception exception) when (IsStoreFailure(exception, readingDocument: true))
        {
            return StoreFailure();
        }
    }

    public async ValueTask<ResourceManagerResult<ResourceScopeResult>> GetScopeAsync(ResourceScope scope, CancellationToken cancellationToken = default)
    {
        if (await CheckAsync(scope, null, ResourceManagerPermissions.ReadScope, cancellationToken).ConfigureAwait(false) is { } error)
        {
            return error;
        }
        try
        {
            var current = await _context.Store.GetAsync(scope, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return Missing(scope);
            }
            var model = await ResourceDocuments.ReadAsync(current, cancellationToken).ConfigureAwait(false);
            var declared = model.Definitions.ToDictionary(entry => entry.Resource.Id, entry => entry.Resource);
            var summaries = new List<ResourceSummary>();
            foreach (var item in current.Resources.Where(item => item.Owner is null))
            {
                if (!declared.TryGetValue(item.Id, out var resource))
                {
                    return StoreFailure(current.Revision);
                }
                summaries.Add(new ResourceSummary(item.Id, resource.Metadata));
            }
            return new ResourceScopeResult(scope, current.Revision, summaries);
        }
        catch (Exception exception) when (IsStoreFailure(exception, readingDocument: true))
        {
            return StoreFailure();
        }
    }

    public async ValueTask<ResourceManagerResult<ResourceReadResult>> GetResourceAsync(ResourceAddress address,
        CancellationToken cancellationToken = default)
    {
        if (await CheckReadAsync(address, cancellationToken).ConfigureAwait(false) is { } error)
        {
            return error;
        }
        try
        {
            var current = await _context.Store.GetAsync(address.Scope, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return Missing(address.Scope);
            }
            var model = await ResourceDocuments.ReadAsync(current, cancellationToken).ConfigureAwait(false);
            var item = current.Resources.FirstOrDefault(item => item.Id == address.Resource);
            if (item is null)
            {
                return Missing(address);
            }
            var resource = item.Owner is null
                ? Find(model, current, item.Id)?.Resource
                : await ResourceDocuments.ReadAsync(address.Scope, item, cancellationToken).ConfigureAwait(false);
            return resource is null ? StoreFailure(current.Revision) : new ResourceReadResult(resource, current.Revision);
        }
        catch (Exception exception) when (IsStoreFailure(exception, readingDocument: true))
        {
            return StoreFailure();
        }
    }

    public ValueTask<ResourceManagerResult<ResourceChangeResult>> ChangeAsync(ResourceChangeRequest request,
        CancellationToken cancellationToken = default)
        => ChangeAsync(request.Resource, request.Revision,
            entry => request.Patch?.Apply(entry, _context.PatchOptions, request.Resource.Scope)
                ?? throw new ArgumentException(ResourceManagerErrorMessages.ChangePropertyMissing), cancellationToken);

    internal ValueTask<ResourceManagerResult<ResourceChangeResult>> ChangeAsync(ResourceAddress address, ResourceChangeDocument document,
        CancellationToken cancellationToken)
        => ChangeAsync(address, document.Revision, entry =>
        {
            if (document.Changes is null || document.Changes.Any(change => string.IsNullOrWhiteSpace(change?.Property)))
            {
                throw new ArgumentException(ResourceManagerErrorMessages.ChangePropertyMissing);
            }
            var values = Array.ConvertAll(document.Changes, change => new KeyValuePair<string, ReadOnlyMemory<byte>>(
                change.Property!, change.Value.ValueKind == JsonValueKind.Undefined
                    ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(change.Value.GetRawText())));
            return ResourcePatchDocument.ApplySerialized(entry, _context.PatchOptions, address.Scope, values);
        }, cancellationToken);

    private ValueTask<ResourceManagerResult<ResourceChangeResult>> ChangeAsync(ResourceAddress address, long revision,
        Func<ResourceDefinition, ResourceDefinition> patch, CancellationToken cancellationToken)
        => WriteAsync<ResourceChangeResult>(address.Scope, address, ResourceManagerPermissions.Write(address.Resource.Category), revision,
            async current =>
            {
                var model = await ResourceDocuments.ReadAsync(current!, cancellationToken).ConfigureAwait(false);
                if (Find(model, current!, address.Resource) is not { } entry)
                {
                    return Missing(address);
                }

                ResourceDefinition changed;
                try
                {
                    changed = patch(entry);
                }
                catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or InvalidDataException or JsonException or FormatException)
                {
                    return new ResourceManagerError(exception is InvalidOperationException ? ResourceManagerErrorCodes.Refused : ResourceManagerErrorCodes.InvalidDocument, exception.Message)
                    {
                        Revision = revision
                    };
                }
                var result = await _deployment.ApplyAsync(Replace(model, entry, changed), current, this, cancellationToken, rebind: true).ConfigureAwait(false);
                return result switch
                {
                    ResourceManagerError error => error,
                    ResourceDeployResult success => new ResourceChangeResult(success.Revision, success.Diagnostics)
                };
            }, cancellationToken);

    public ValueTask<ResourceManagerResult<ResourceReadResult>> InvokeActionAsync(ResourceAddress address, ResourceName action,
        JsonElement input, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => WriteAsync<ResourceReadResult>(address.Scope, address, ResourceManagerPermissions.Action(address.Resource.Category, action.Value),
            expectedRevision, async current =>
            {
                var model = await ResourceDocuments.ReadAsync(current!, cancellationToken).ConfigureAwait(false);
                if (Find(model, current!, address.Resource) is not { } entry)
                {
                    return Missing(address);
                }
                var before = await ResourceDocuments.WriteAsync(entry.Resource, cancellationToken).ConfigureAwait(false);
                var invocation = new ResourceActionContext
                {
                    Address = address,
                    Revision = current!.Revision,
                    Resource = entry.Resource,
                    Action = action,
                    Input = input.ValueKind == JsonValueKind.Undefined ? JsonElement.Parse("null") : input.Clone(),
                    Credential = _credential
                };
                try
                {
                    await _context.Pipeline.InvokeAsync(invocation, cancellationToken).ConfigureAwait(false);
                    if (invocation.Result.Value is null)
                    {
                        return ActionFailed(address, current.Revision);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    return ActionFailed(address, current.Revision);
                }
                if (invocation.Result is ResourceActionError failure)
                {
                    return new ResourceManagerError(failure.Code, failure.Message) { Revision = current.Revision };
                }
                if (invocation.Result is not Resource updated || updated.Id != address.Resource)
                {
                    return new ResourceManagerError(ResourceManagerErrorCodes.Refused, ResourceManagerErrorMessages.ActionResultMissing) { Revision = current.Revision };
                }
                byte[] after;
                try
                {
                    after = await ResourceDocuments.WriteAsync(updated, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidDataException or NotSupportedException)
                {
                    return new ResourceManagerError(ResourceManagerErrorCodes.InvalidModel, exception.Message) { Revision = current.Revision };
                }
                if (before.AsSpan().SequenceEqual(after))
                {
                    return new ResourceReadResult(updated, current.Revision);
                }

                // Only replace the target. Mutations through a resolved binding cannot change its neighbours.
                var clean = await ResourceDocuments.ReadAsync(current, cancellationToken).ConfigureAwait(false);
                if (Find(clean, current, updated.Id) is not { } original)
                {
                    return StoreFailure(current.Revision);
                }
                var next = Replace(clean, original, new ResourceDefinition(updated, entry.Category));
                var result = await _deployment.ApplyAsync(next, current, this, cancellationToken, rebind: true).ConfigureAwait(false);
                return result switch
                {
                    ResourceManagerError error => error,
                    ResourceDeployResult success => new ResourceReadResult(updated, success.Revision)
                };
            }, cancellationToken);

    private async ValueTask<ResourceManagerResult<T>> WriteAsync<T>(ResourceScope scope, ResourceAddress? address, string permission,
        long? expectedRevision, Func<ResourceManagerSnapshot?, ValueTask<ResourceManagerResult<T>>> operation,
        CancellationToken cancellationToken, bool create = false) where T : notnull
    {
        var previous = _writers.Value;
        var held = previous ?? ImmutableDictionary.Create<IResourceManagerStore, ResourceScope>(ReferenceEqualityComparer.Instance);
        if (held.TryGetValue(_context.Store, out var heldScope))
        {
            return new ResourceManagerError(ResourceManagerErrorCodes.Refused, string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.ReentrantWrite, heldScope.GetPath()));
        }

        if (await CheckAsync(scope, address, permission, cancellationToken, create).ConfigureAwait(false) is { } error)
        {
            return error;
        }

        long revision = 0;
        var readingDocument = false;
        IAsyncDisposable? writer = null;
        ResourceManagerResult<T> result;
        var releaseFailed = false;
        try
        {
            writer = await _context.Store.AcquireWriterAsync(scope, cancellationToken).ConfigureAwait(false);
            _writers.Value = held.Add(_context.Store, scope);
            readingDocument = true;
            var current = await _context.Store.GetAsync(scope, cancellationToken).ConfigureAwait(false);
            if (!create && current is null)
            {
                return Missing(scope);
            }
            revision = current?.Revision ?? 0;
            if (expectedRevision is { } expected && revision != expected)
            {
                return Conflict(revision);
            }
            if (current is not null && address is null)
            {
                await ResourceDocuments.ReadAsync(current, cancellationToken).ConfigureAwait(false);
            }
            readingDocument = false;
            result = await operation(current).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsStoreFailure(exception, readingDocument))
        {
            return StoreFailure(revision);
        }
        finally
        {
            if (writer is not null)
            {
                try
                {
                    await writer.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A lease cleanup failure cannot undo a commit or replace a cancellation or exception.
                    releaseFailed = true;
                }
            }
            _writers.Value = previous;
        }
        if (releaseFailed)
        {
            var warning = new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, ResourceManagerErrorCodes.WriterReleaseFailedDiagnostic,
                string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.WriterReleaseFailed, scope.GetPath()));
            if (result.Value is ResourceDeployResult deploy)
            {
                return (T)(object)(deploy with { Diagnostics = [.. deploy.Diagnostics, warning] });
            }
            if (result.Value is ResourceChangeResult change)
            {
                return (T)(object)(change with { Diagnostics = [.. change.Diagnostics, warning] });
            }
        }
        return result;
    }

    internal ValueTask<ResourceManagerError?> CheckReadAsync(ResourceAddress address, CancellationToken cancellationToken)
        => CheckAsync(address.Scope, address, ResourceManagerPermissions.Read(address.Resource.Category), cancellationToken);

    private async ValueTask<ResourceManagerError?> CheckAsync(ResourceScope scope, ResourceAddress? address, string permission,
        CancellationToken cancellationToken, bool create = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var access = _context.AccessProvider;
        if (access is not null && _credential is null)
        {
            return CredentialRequired();
        }
        var tenant = TenantOf(scope);
        if (tenant != _context.Tenant)
        {
            if (!create)
            {
                return Missing(scope);
            }
            var message = string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.TenantMismatch, tenant.Name);
            return new ResourceManagerError(ResourceManagerErrorCodes.TenantMismatch, message)
            {
                Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, ResourceManagerErrorCodes.TenantMismatchDiagnostic, message)]
            };
        }
        if (access is not null)
        {
            bool granted = address is { } resource
                ? await access.CheckAccessAsync(_credential!, permission, resource, cancellationToken).ConfigureAwait(false)
                : await access.CheckAccessAsync(_credential!, permission, scope, cancellationToken).ConfigureAwait(false);
            if (!granted)
            {
                return new ResourceManagerError(ResourceManagerErrorCodes.AccessDenied, string.Format(CultureInfo.CurrentCulture,
                    ResourceManagerErrorMessages.AccessDenied, permission, address?.Value ?? scope.GetPath()));
            }
        }
        return null;
    }

    private static ResourceManagerError CredentialRequired()
        => new(ResourceManagerErrorCodes.CredentialRequired, ResourceManagerErrorMessages.HttpCredentialRequired);

    internal static bool IsStoreFailure(Exception exception, bool readingDocument = false)
        => exception is IOException or UnauthorizedAccessException or InvalidDataException || (readingDocument && exception is JsonException);

    internal static ResourceManagerError StoreFailure(long revision = 0)
        => new(ResourceManagerErrorCodes.StoreFailure, ResourceManagerErrorMessages.StoreFailure) { Revision = revision };

    internal static TenantId TenantOf(ResourceScope scope)
        => scope.IsApplication(out var application) ? application.Tenant : scope.IsTenant(out var tenant) ? tenant : default;

    private static ResourceManagerError ActionFailed(ResourceAddress address, long revision)
    {
        var message = string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ActionFailed, address.Resource);
        return new ResourceManagerError(ResourceManagerErrorCodes.ActionFailed, message)
        {
            Revision = revision,
            Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, ResourceManagerErrorCodes.ActionFailedDiagnostic,
                message) { Resource = address.Resource }]
        };
    }

    internal static ResourceManagerError Conflict(long revision)
        => new(ResourceManagerErrorCodes.RevisionConflict, ResourceManagerErrorMessages.RevisionChanged) { Revision = revision };

    private static ResourceManagerError Missing(ResourceScope scope)
        => new(ResourceManagerErrorCodes.DeploymentMissing, string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.DeploymentMissing, scope.GetPath()));

    private static ResourceManagerError Missing(ResourceAddress address)
        => new(ResourceManagerErrorCodes.ResourceMissing, string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.ResourceMissing, address.Resource));

    private static ResourceDefinition? Find(ResourceModel model, ResourceManagerSnapshot current, ResourceId id)
        => current.Resources.Any(item => item.Id == id && item.Owner is null)
            ? model.Definitions.FirstOrDefault(entry => entry.Resource.Id == id) : null;

    private static ResourceModel Replace(ResourceModel model, ResourceDefinition original, ResourceDefinition replacement)
        => new(model.Scope, model.Definitions.Select(entry => entry == original ? replacement : entry).ToArray());
}
