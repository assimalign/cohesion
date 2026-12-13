using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client;

/// <summary>
/// Deploys, reads, changes and acts on resources through a resource manager's HTTP endpoint.
/// </summary>
public sealed class ResourceManagerClient : IResourceManagerClient, IDisposable
{
    private static readonly ResourceManagerHttpJson _json = ResourceManagerHttpJson.Default;
    private readonly HttpClient _http;
    private readonly ResourcePatchOptions _patchOptions = new();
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
    /// Registers the declared properties used to encode patch requests for a resource category.
    /// </summary>
    /// <typeparam name="TProperties">The declared properties type for the category.</typeparam>
    /// <param name="category">The resource category.</param>
    /// <param name="configure">Configures codecs for properties that need custom value encodings.</param>
    /// <returns>The client.</returns>
    public ResourceManagerClient AddPatchContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties>(ResourceCategory category,
        Action<ResourcePatchContract<TProperties>>? configure = null) where TProperties : ResourceProperties
    {
        lock (_registrations)
        {
            _patchOptions.Add(category, configure);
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
        await Serialization.ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model, cancellationToken).ConfigureAwait(false);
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
    /// <exception cref="InvalidOperationException">No resource converter is registered for the category.</exception>
    public async ValueTask<ResourceReadResult> GetResourceAsync(ResourceAddress resource, CancellationToken cancellationToken = default)
    {
        RequireTenant(resource.Application);
        var path = ResourceManagerHttpProtocol.ResourcePath(resource);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var result = await SendAsync(request, _json.ResourceReadDocument, cancellationToken).ConfigureAwait(false);
        var read = await ResourceManagerHttpProtocol.ReadResourceAsync(resource.Application, result.Resource, cancellationToken).ConfigureAwait(false);
        if (read.Id != resource.Resource)
        {
            throw new InvalidDataException(ErrorMessages.HttpResourceMismatch);
        }
        return new ResourceReadResult(read, result.Revision);
    }

    /// <inheritdoc />
    public async ValueTask<ResourceChangeResult> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireTenant(request.Resource.Application);
        var path = ResourceManagerHttpProtocol.ResourcePath(request.Resource);
        ArgumentNullException.ThrowIfNull(request.Patch);
        ResourceChangeDocument document;
        lock (_registrations)
        {
            var category = request.Resource.Resource.Category;
            if (request.Patch.PropertiesType is { } propertiesType)
            {
                if (!_patchOptions.TryGetContract(category, out var contract))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.HttpPatchContractUnregistered, category));
                }
                if (contract.PropertiesType != propertiesType)
                {
                    throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.HttpPatchContractMismatch, propertiesType.Name, category), nameof(request));
                }
            }
            document = new ResourceChangeDocument(request.Revision, request.Patch.Changes.Select(change =>
                new PropertyChangeDocument(change.Key,
                    ResourceManagerHttpProtocol.WriteChangeValue(_patchOptions, category, change.Key, change.Value))).ToArray());
        }
        using var message = new HttpRequestMessage(HttpMethod.Patch, path);
        message.Content = JsonContent(document, _json.ResourceChangeDocument);
        return await SendAsync(message, _json.ResourceChangeResult, cancellationToken, acceptDiagnostics: true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceActionRequest request,
        CancellationToken cancellationToken = default)
        => InvokeActionCoreAsync(request, static output => new ResourceActionResult(ResourceManagerHttpProtocol.ReadValue(output)),
            cancellationToken);

    /// <summary>
    /// Invokes a resource action and reads its successful output as a typed value.
    /// </summary>
    /// <typeparam name="TOutput">The successful output type.</typeparam>
    /// <param name="request">The resource, revision, action name and input.</param>
    /// <param name="readOutput">Reads a successful output from its wire value.</param>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>The typed output or the action's reported error.</returns>
    public ValueTask<ResourceManagerResult<TOutput>> InvokeActionAsync<TOutput>(ResourceActionRequest request,
        Func<JsonElement, TOutput> readOutput, CancellationToken cancellationToken = default)
        where TOutput : notnull
    {
        ArgumentNullException.ThrowIfNull(readOutput);
        return InvokeActionCoreAsync(request, readOutput, cancellationToken);
    }

    private async ValueTask<ResourceManagerResult<TOutput>> InvokeActionCoreAsync<TOutput>(ResourceActionRequest request,
        Func<JsonElement, TOutput> readOutput, CancellationToken cancellationToken)
        where TOutput : notnull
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
        return await SendAsync<ResourceActionResultDocument, ResourceManagerResult<TOutput>>(
            message, _json.ResourceActionResultDocument, cancellationToken,
            result => readOutput(result.Output),
            static error => new ResourceManagerError(error.Code, error.Message)).ConfigureAwait(false);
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

    private ValueTask<T> SendAsync<T>(HttpRequestMessage request, JsonTypeInfo<T> type,
        CancellationToken cancellationToken, bool acceptDiagnostics = false)
        => SendAsync(request, type, cancellationToken, static document => document, acceptDiagnostics: acceptDiagnostics);

    private async ValueTask<TResult> SendAsync<TDocument, TResult>(HttpRequestMessage request, JsonTypeInfo<TDocument> type,
        CancellationToken cancellationToken, Func<TDocument, TResult> readSuccess,
        Func<ResourceErrorDocument, TResult>? readActionError = null, bool acceptDiagnostics = false)
    {
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.OK || (acceptDiagnostics && (int)response.StatusCode == 422))
        {
            using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var document = await ResourceManagerHttpProtocol.ReadAsync(body, type, cancellationToken).ConfigureAwait(false);
            return readSuccess(document);
        }

        string message;
        string? code = null;
        using (var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var error = await ResourceManagerHttpProtocol.ReadAsync(body, _json.ResourceErrorDocument, cancellationToken).ConfigureAwait(false);
                if (readActionError is not null && (int)response.StatusCode == 422)
                {
                    return readActionError(error);
                }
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
