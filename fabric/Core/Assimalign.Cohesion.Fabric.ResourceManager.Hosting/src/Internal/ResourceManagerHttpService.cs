using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Http.Connections;
using Assimalign.Cohesion.Web;
using Assimalign.Cohesion.Web.Hosting;
using Assimalign.Cohesion.Web.Routing;

using HttpStatusCode = Assimalign.Cohesion.Http.HttpStatusCode;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceManagerHttpService : IHostService, IDisposable, IAsyncDisposable
{
    private const string callerItem = "ResourceManager.Caller";
    private static readonly ResourceManagerJson _json = ResourceManagerJson.Default;
    private readonly ResourceManagerApplication _manager;
    private readonly WebApplication _application;
    private TcpConnectionListener? _listener;

    internal ResourceManagerHttpService(ResourceManagerApplication manager, IPEndPoint endpoint)
    {
        _manager = manager;
        var builder = WebApplication.CreateBuilder();
        ((IWebApplicationBuilder)builder).AddFeature(new RoutingBuilder().Build());
        builder.Server.UseServer(options => options.UseHttp1(() =>
            _listener = TcpConnectionListener.Create(tcp => tcp.EndPoint = endpoint)));
        _application = builder.Build();

        var routes = _application.UseRouting();
        _application.Use((context, next) => DispatchAsync(context, next.Invoke));
        const string tenant = "/tenants/{tenant}";
        routes.Map(HttpMethod.Get, tenant + "/applications", new RouterRouteHandler(ListAsync));
        foreach (var scope in new[] { tenant, tenant + "/applications/{application}" })
        {
            var resource = scope + "/providers/{namespace}/{type}/resources/{name}";
            routes.Map(HttpMethod.Post, scope, new RouterRouteHandler(DeployAsync));
            routes.Map(HttpMethod.Get, scope, new RouterRouteHandler(ReadScopeAsync));
            routes.Map(HttpMethod.Delete, scope, new RouterRouteHandler(DeleteAsync));
            routes.Map(HttpMethod.Get, resource, new RouterRouteHandler(ReadResourceAsync));
            routes.Map(HttpMethod.Patch, resource, new RouterRouteHandler(ChangeAsync));
            routes.Map(HttpMethod.Post, resource + "/actions/{verb}", new RouterRouteHandler(ActAsync));
        }
    }

    public ServiceId Id { get; } = ServiceId.New();

    internal IPEndPoint? BoundEndpoint => _listener?.EndPoint as IPEndPoint;

    public Task StartAsync(CancellationToken cancellationToken = default)
        => ((IHost)_application).StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken = default)
        => ((IHost)_application).StopAsync(cancellationToken);

    public void Dispose() => ((IDisposable)_application).Dispose();

    public ValueTask DisposeAsync() => ((IAsyncDisposable)_application).DisposeAsync();

    private async Task DispatchAsync(IHttpContext context, Func<IHttpContext, Task> next)
    {
        context.Response.Headers[HttpHeaderKey.CacheControl] = "no-store";
        try
        {
            var client = _manager.Operations;
            if (_manager.Context.AccessProvider is not null)
            {
                if (!context.Request.Headers.TryGetValue(HttpHeaderKey.Authorization, out var values) ||
                    values.Count != 1 || values[0] is not { } authorization ||
                    !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(authorization[7..]))
                {
                    context.Response.Headers[HttpHeaderKey.WWWAuthenticate] = "Bearer";
                    await ErrorAsync(context, ResourceManagerErrorCodes.CredentialRequired, ResourceManagerErrorMessages.HttpCredentialRequired).ConfigureAwait(false);
                    return;
                }

                client = client.AsCaller(authorization[7..].TrimStart());
            }

            if (context.TryGetRouteValues(out var routeValues) && routeValues!.TryGetValue("tenant", out var value) &&
                value is string tenant && !string.Equals(tenant, _manager.Context.Tenant.Name.Value, StringComparison.Ordinal))
            {
                await ErrorAsync(context, ResourceManagerErrorCodes.DeploymentMissing, string.Format(CultureInfo.CurrentCulture,
                    ResourceManagerErrorMessages.HttpWrongTenant, tenant)).ConfigureAwait(false);
                return;
            }

            context.Items[callerItem] = client;
            await next(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestCancelled.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (!context.HasResponseStarted && context.Items.ContainsKey(callerItem) &&
            exception is JsonException or FormatException or ArgumentException or InvalidDataException)
        {
            await ErrorAsync(context, ResourceManagerErrorCodes.InvalidDocument, ResourceManagerErrorMessages.HttpDocumentMalformed).ConfigureAwait(false);
        }
        catch (Exception) when (!context.HasResponseStarted)
        {
            // Never expose provider exceptions, credentials or local file names to an HTTP caller.
            await ErrorAsync(context, ResourceManagerErrorCodes.ServerError, ResourceManagerErrorMessages.HttpServerError).ConfigureAwait(false);
        }
    }

    private static async Task DeployAsync(IHttpContext context)
    {
        var scope = GetScope(context);
        var revision = ExpectedRevision(context);
        var model = await ResourceModelSerializer.Default.DeserializeResourceModelAsync(context.Request.Body, context.RequestCancelled)
            .ConfigureAwait(false);
        if (!scope.Equals(model.Scope))
        {
            await ErrorAsync(context, ResourceManagerErrorCodes.ScopeMismatch, ResourceManagerErrorMessages.ScopeMismatch).ConfigureAwait(false);
            return;
        }
        var result = await Caller(context).DeployAsync(model, revision, context.RequestCancelled).ConfigureAwait(false);
        await RespondDeploymentAsync(context, result).ConfigureAwait(false);
    }

    private static async Task DeleteAsync(IHttpContext context)
    {
        var scope = GetScope(context);
        var revision = ExpectedRevision(context);
        var result = await Caller(context).DeleteAsync(scope, revision, context.RequestCancelled).ConfigureAwait(false);
        await RespondDeploymentAsync(context, result).ConfigureAwait(false);
    }

    private static async Task ListAsync(IHttpContext context)
    {
        var result = await Caller(context).ListScopesAsync(context.RequestCancelled).ConfigureAwait(false);
        if (result is ResourceManagerError error)
        {
            await ErrorAsync(context, error).ConfigureAwait(false);
            return;
        }
        var scopes = (IReadOnlyList<ResourceScopeSummary>)result.Value!;
        var applications = scopes.Where(item => item.Scope.IsApplication(out _))
            .Select(item => new ResourceScopeSummaryDocument(item.Scope.GetPath(), item.Revision)).ToArray();
        await RespondAsync(context, 200, applications, _json.ResourceScopeSummaryDocumentArray).ConfigureAwait(false);
    }

    private static async Task ReadScopeAsync(IHttpContext context)
    {
        var scope = GetScope(context);
        var result = await Caller(context).GetScopeAsync(scope, context.RequestCancelled).ConfigureAwait(false);
        if (result is ResourceScopeResult read)
        {
            var document = new ResourceScopeDocument(read.Scope.GetPath(), read.Revision, read.Resources);
            await RespondAsync(context, 200, document, _json.ResourceScopeDocument, read.Revision).ConfigureAwait(false);
            return;
        }
        await ErrorAsync(context, (ResourceManagerError)result.Value!).ConfigureAwait(false);
    }

    private static async Task ReadResourceAsync(IHttpContext context)
    {
        var address = GetAddress(context);
        var result = await Caller(context).GetResourceAsync(address, context.RequestCancelled).ConfigureAwait(false);
        await RespondResourceAsync(context, result).ConfigureAwait(false);
    }

    private static async Task ChangeAsync(IHttpContext context)
    {
        var document = await ReadBodyAsync(context, _json.ResourceChangeDocument).ConfigureAwait(false);
        if (ExpectedRevision(context) is { } revision && revision != document.Revision)
        {
            await ErrorAsync(context, ResourceManagerErrorCodes.RevisionConflict, ResourceManagerErrorMessages.RevisionChanged).ConfigureAwait(false);
            return;
        }
        var address = GetAddress(context);
        var result = await Caller(context).ChangeAsync(address, document, context.RequestCancelled).ConfigureAwait(false);
        if (result is ResourceChangeResult change)
        {
            await RespondAsync(context, 200, change, _json.ResourceChangeResult, change.Revision).ConfigureAwait(false);
            return;
        }
        await ErrorAsync(context, (ResourceManagerError)result.Value!).ConfigureAwait(false);
    }

    private static async Task ActAsync(IHttpContext context)
    {
        var document = await ReadBodyAsync(context, _json.ResourceActionDocument).ConfigureAwait(false);
        if (ExpectedRevision(context) is { } revision && revision != document.Revision)
        {
            await ErrorAsync(context, ResourceManagerErrorCodes.RevisionConflict, ResourceManagerErrorMessages.RevisionChanged).ConfigureAwait(false);
            return;
        }
        var address = GetAddress(context);
        ResourceName verb = RouteValue(context, "verb");
        var result = await Caller(context).InvokeActionAsync(address, verb, document.Input,
            document.Revision, context.RequestCancelled).ConfigureAwait(false);
        await RespondResourceAsync(context, result).ConfigureAwait(false);
    }

    private static long? ExpectedRevision(IHttpContext context)
    {
        if (!context.Request.Headers.TryGetValue(HttpHeaderKey.IfMatch, out var values))
        {
            return null;
        }
        if (values.Count != 1 || values[0] is not { } value)
        {
            throw new FormatException(ResourceManagerErrorMessages.RevisionInvalid);
        }
        var text = value.AsSpan().Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            text = text[1..^1];
        }
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            ? revision : throw new FormatException(ResourceManagerErrorMessages.RevisionInvalid);
    }

    private static ResourceManagerOperations Caller(IHttpContext context)
    {
        // All route and body parsing is complete. Exceptions from here on are server faults.
        var caller = (ResourceManagerOperations)context.Items[callerItem]!;
        context.Items.Remove(callerItem);
        return caller;
    }

    private static ResourceScope GetScope(IHttpContext context)
    {
        var tenant = new TenantId(new TenantName(RouteValue(context, "tenant")));
        return context.TryGetRouteValues(out var values) && values!.TryGetValue("application", out var value) && value is string name
            ? new ApplicationId(tenant, name) : tenant;
    }

    private static ResourceAddress GetAddress(IHttpContext context)
        => new(GetScope(context), new ResourceId(RouteValue(context, "name"),
            new ResourceCategory(RouteValue(context, "namespace"), RouteValue(context, "type"))));

    private static string RouteValue(IHttpContext context, string key)
        => context.TryGetRouteValues(out var values) && values!.TryGetValue(key, out var value) && value is string text
            ? text : throw new FormatException(ResourceManagerErrorMessages.HttpPathSegmentMissing);

    private static async ValueTask<T> ReadBodyAsync<T>(IHttpContext context, JsonTypeInfo<T> type)
        => await JsonSerializer.DeserializeAsync(context.Request.Body, type, context.RequestCancelled).ConfigureAwait(false)
            ?? throw new JsonException(ResourceManagerErrorMessages.HttpDocumentEmpty);

    private static Task RespondDeploymentAsync(IHttpContext context, ResourceManagerResult<ResourceDeployResult> result)
        => result is ResourceDeployResult deploy
            ? RespondAsync(context, 200, new ResourceDeployDocument(deploy.Scope.GetPath(), deploy.Revision, deploy.Diagnostics),
                _json.ResourceDeployDocument, deploy.Revision)
            : ErrorAsync(context, (ResourceManagerError)result.Value!);

    private static async Task RespondResourceAsync(IHttpContext context, ResourceManagerResult<ResourceReadResult> result)
    {
        if (result is ResourceReadResult read)
        {
            var bytes = await ResourceDocuments.WriteAsync(read.Resource, context.RequestCancelled).ConfigureAwait(false);
            await RespondAsync(context, 200, new ResourceReadDocument(read.Revision, JsonElement.Parse(bytes)), _json.ResourceReadDocument, read.Revision)
                .ConfigureAwait(false);
            return;
        }
        await ErrorAsync(context, (ResourceManagerError)result.Value!).ConfigureAwait(false);
    }

    private static Task ErrorAsync(IHttpContext context, ResourceManagerError error)
    {
        var status = error.Code switch
        {
            ResourceManagerErrorCodes.RevisionConflict => 412,
            ResourceManagerErrorCodes.DeploymentMissing or ResourceManagerErrorCodes.ResourceMissing => 404,
            ResourceManagerErrorCodes.CredentialRequired => 401,
            ResourceManagerErrorCodes.AccessDenied => 403,
            ResourceManagerErrorCodes.Argument or ResourceManagerErrorCodes.Refused or ResourceManagerErrorCodes.InvalidDocument or
                ResourceManagerErrorCodes.ScopeMismatch or ResourceManagerErrorCodes.TenantMismatch => 400,
            ResourceManagerErrorCodes.StoreFailure or ResourceManagerErrorCodes.ServerError => 500,
            _ => 422
        };
        return RespondAsync(context, status, error, _json.ResourceManagerError);
    }

    private static Task ErrorAsync(IHttpContext context, string code, string message)
        => ErrorAsync(context, new ResourceManagerError(code, message));

    private static Task RespondAsync<T>(IHttpContext context, int status, T value, JsonTypeInfo<T> type, long? revision = null)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, type);
        context.Response.StatusCode = (HttpStatusCode)status;
        if (revision is { } current)
        {
            context.Response.Headers[HttpHeaderKey.ETag] = $"\"{current.ToString(CultureInfo.InvariantCulture)}\"";
        }
        context.Response.Headers[HttpHeaderKey.ContentType] = "application/json";
        context.Response.Headers[HttpHeaderKey.ContentLength] = data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return context.Response.Body.WriteAsync(data.AsMemory(), context.RequestCancelled).AsTask();
    }
}
