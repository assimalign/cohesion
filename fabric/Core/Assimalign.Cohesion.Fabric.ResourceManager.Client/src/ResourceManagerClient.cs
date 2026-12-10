using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client;

/// <summary>
/// Deploys, reads, changes and acts on resources through a resource manager's HTTP endpoint.
/// </summary>
public sealed class ResourceManagerClient : IResourceManagerClient, IDisposable
{
    private static readonly ResourceManagerHttpJson _json = ResourceManagerHttpJson.Default;
    private readonly HttpClient _http;
    private readonly ResourceModelSerializerContext _serializerContext = new();
    private readonly Lock _registrations = new();
    private readonly TenantId _tenant;

    private ResourceManagerClient(Uri address, TenantId tenant, AuthenticationHeaderValue? authorization)
    {
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = address,
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.Authorization = authorization;
        _tenant = tenant;
    }

    /// <summary>
    /// Creates a client for a resource manager endpoint.
    /// </summary>
    /// <param name="address">The absolute HTTP address of the resource manager, with no path prefix.</param>
    /// <param name="tenant">The tenant served by the resource manager.</param>
    /// <param name="credential">The bearer credential, when the server requires one.</param>
    /// <returns>The client. Dispose it when no more operations will use it.</returns>
    /// <exception cref="ArgumentException">The address is relative, uses a scheme other than HTTP or has a path prefix, or the tenant or credential is blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is <see langword="null"/>.</exception>
    public static ResourceManagerClient Create(Uri address, TenantId tenant, string? credential = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || address.Scheme != Uri.UriSchemeHttp)
        {
            throw new ArgumentException(ErrorMessages.HttpAddressInvalid, nameof(address));
        }
        if (address.AbsolutePath is not ("" or "/"))
        {
            throw new ArgumentException(ErrorMessages.HttpAddressPathInvalid, nameof(address));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant.Value, nameof(tenant));
        if (credential is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        }

        var authorization = credential is null ? null : new AuthenticationHeaderValue("Bearer", credential);
        return new ResourceManagerClient(address, tenant, authorization);
    }

    /// <summary>
    /// Registers a resource category to read from the server.
    /// </summary>
    /// <typeparam name="TResource">The type that reads documents for the category.</typeparam>
    /// <returns>The client.</returns>
    /// <exception cref="InvalidOperationException">A type is already registered for the category.</exception>
    public ResourceManagerClient AddResourceType<TResource>() where TResource : Resource, IResourceReadable<TResource>
    {
        lock (_registrations)
        {
            _serializerContext.Add<TResource>();
        }
        return this;
    }

    /// <summary>
    /// Gets an application runner that deploys over HTTP, prints the revision and diagnostics, and throws on deployment errors.
    /// </summary>
    /// <returns>A runner that uses this client for its lifetime.</returns>
    public IApplicationRunner AsRunner() => new ResourceManagerApplicationRunner(this, Resources.Revision, Resources.Diagnostic, ErrorMessages.DeploymentFailed);

    /// <inheritdoc />
    public async ValueTask<ResourceDeployResult> DeployAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        RequireTenant(model.Application);
        var path = ResourceManagerHttpProtocol.ApplicationPath(model.Application);
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(model, stream, cancellationToken).ConfigureAwait(false);
        stream.Position = 0;
        using var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StreamContent(stream)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return await SendAsync(request, _json.ResourceDeployResult, cancellationToken, acceptDiagnostics: true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ResourceApplicationSummary>> GetApplicationsAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ResourceManagerHttpProtocol.ApplicationsPath(_tenant));
        return await SendAsync(request, _json.IReadOnlyListResourceApplicationSummary, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ResourceApplicationResult> GetApplicationAsync(ApplicationId application, CancellationToken cancellationToken = default)
    {
        RequireTenant(application);
        using var request = new HttpRequestMessage(HttpMethod.Get, ResourceManagerHttpProtocol.ApplicationPath(application));
        return await SendAsync(request, _json.ResourceApplicationResult, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">No resource type is registered for the category.</exception>
    public async ValueTask<ResourceReadResult> GetResourceAsync(ResourceAddress resource, CancellationToken cancellationToken = default)
    {
        RequireTenant(resource.Application);
        var path = ResourceManagerHttpProtocol.ResourcePath(resource);
        lock (_registrations)
        {
            if (!_serializerContext.Contains(resource.Resource.Category))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.HttpCategoryUnregistered, resource.Resource.Category));
            }
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var result = await SendAsync(request, _json.ResourceReadDocument, cancellationToken).ConfigureAwait(false);
        lock (_registrations)
        {
            var read = ResourceManagerHttpProtocol.ReadResource(resource.Application, result.Resource, _serializerContext);
            if (read.Id != resource.Resource)
            {
                throw new InvalidDataException(ErrorMessages.HttpResourceMismatch);
            }
            return new ResourceReadResult(read, result.Revision);
        }
    }

    /// <inheritdoc />
    public async ValueTask<ResourceChangeResult> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireTenant(request.Resource.Application);
        var path = ResourceManagerHttpProtocol.ResourcePath(request.Resource);
        ArgumentNullException.ThrowIfNull(request.Changes);
        var document = new ResourceChangeDocument(request.Revision, request.Changes.Select(static change =>
        {
            ArgumentNullException.ThrowIfNull(change);
            return new PropertyChangeDocument(change.Property, ResourceManagerHttpProtocol.WriteValue(change.Value));
        }).ToArray());
        using var message = new HttpRequestMessage(HttpMethod.Patch, path);
        message.Content = JsonContent(document, _json.ResourceChangeDocument);
        return await SendAsync(message, _json.ResourceChangeResult, cancellationToken, acceptDiagnostics: true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ApplicationId.Tenant != request.TenantId)
        {
            throw new KeyNotFoundException(ErrorMessages.HttpDeploymentMissing);
        }

        RequireTenant(request.ApplicationId);
        var address = new ResourceAddress(request.ApplicationId, request.Resource);
        using var message = new HttpRequestMessage(HttpMethod.Post, ResourceManagerHttpProtocol.ActionPath(address, request.Action));
        message.Content = JsonContent(new ResourceActionDocument(request.Revision, ResourceManagerHttpProtocol.WriteValue(request.Input)),
            _json.ResourceActionDocument);
        var result = await SendAsync(message, _json.ResourceActionResultDocument, cancellationToken).ConfigureAwait(false);
        return new ResourceActionResult(ResourceManagerHttpProtocol.ReadValue(result.Output));
    }

    /// <summary>
    /// Releases the HTTP client and its connections.
    /// </summary>
    public void Dispose() => _http.Dispose();

    private void RequireTenant(ApplicationId application)
    {
        if (application.Tenant != _tenant)
        {
            throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.HttpWrongTenant, application.Tenant.Name.Value));
        }
    }

    private static HttpContent JsonContent<T>(T body, JsonTypeInfo<T> type)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, type));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private async ValueTask<T> SendAsync<T>(HttpRequestMessage request, JsonTypeInfo<T> type,
        CancellationToken cancellationToken, bool acceptDiagnostics = false)
    {
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.OK || (acceptDiagnostics && (int)response.StatusCode == 422))
        {
            using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await ResourceManagerHttpProtocol.ReadAsync(body, type, cancellationToken).ConfigureAwait(false);
        }

        string message;
        string? code = null;
        using (var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var error = await ResourceManagerHttpProtocol.ReadAsync(body, _json.ResourceErrorDocument, cancellationToken).ConfigureAwait(false);
                message = error.Message;
                code = error.Code;
            }
            catch (InvalidDataException)
            {
                // A transport rejection can arrive without a resource manager envelope.
                message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.HttpRequestFailed, (int)response.StatusCode);
            }
        }

        throw code switch
        {
            ResourceManagerHttpProtocol.RevisionConflict or ResourceManagerHttpProtocol.Refused => new InvalidOperationException(message),
            ResourceManagerHttpProtocol.DeploymentMissing => new KeyNotFoundException(message),
            ResourceManagerHttpProtocol.AccessDenied => new UnauthorizedAccessException(message),
            ResourceManagerHttpProtocol.InvalidDocument => new InvalidDataException(message),
            ResourceManagerHttpProtocol.Argument => new ArgumentException(message),
            null => response.StatusCode switch
            {
                HttpStatusCode.Forbidden => new UnauthorizedAccessException(message),
                HttpStatusCode.NotFound => new KeyNotFoundException(message),
                HttpStatusCode.Conflict => new InvalidOperationException(message),
                HttpStatusCode.BadRequest => new ArgumentException(message),
                _ => new HttpRequestException(message, null, response.StatusCode)
            },
            _ => new HttpRequestException(message, null, response.StatusCode)
        };
    }
}
