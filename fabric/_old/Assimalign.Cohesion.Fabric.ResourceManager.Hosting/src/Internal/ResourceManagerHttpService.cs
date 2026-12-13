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
using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Internal;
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
    private static readonly ResourceManagerHttpJson _json = ResourceManagerHttpJson.Default;
    private readonly ResourceManagerHost _manager;
    private readonly WebApplication _application;
    private TcpConnectionListener? _listener;

    internal ResourceManagerHttpService(ResourceManagerHost manager, IPEndPoint endpoint)
    {
        _manager = manager;
        var builder = WebApplication.CreateBuilder();
        ((IWebApplicationBuilder)builder).AddFeature(new RoutingBuilder().Build());
        builder.Server.UseServer(options => options.UseHttp1(() =>
            _listener = TcpConnectionListener.Create(tcp => tcp.EndPoint = endpoint)));
        _application = builder.Build();

        var routes = _application.UseRouting();
        _application.Use((context, next) => DispatchAsync(context, next.Invoke));
        routes.Map(HttpMethod.Put, ResourceManagerHttpProtocol.ApplicationRoute, new RouterRouteHandler(DeployAsync));
        routes.Map(HttpMethod.Get, ResourceManagerHttpProtocol.ApplicationsRoute, new RouterRouteHandler(ListAsync));
        routes.Map(HttpMethod.Get, ResourceManagerHttpProtocol.ApplicationRoute, new RouterRouteHandler(ReadApplicationAsync));
        routes.Map(HttpMethod.Get, ResourceManagerHttpProtocol.ResourceRoute, new RouterRouteHandler(ReadResourceAsync));
        routes.Map(HttpMethod.Patch, ResourceManagerHttpProtocol.ResourceRoute, new RouterRouteHandler(ChangeAsync));
        routes.Map(HttpMethod.Post, ResourceManagerHttpProtocol.ActionRoute, new RouterRouteHandler(ActAsync));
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

            var client = (IResourceManagerClient)_manager;
            if (_manager.Context.AccessProvider is not null)
            {
                if (!context.Request.Headers.TryGetValue(HttpHeaderKey.Authorization, out var values) ||
                    values.Count != 1 || values[0] is not { } authorization ||
                    !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(authorization[7..]))
                {
                    context.Response.Headers[HttpHeaderKey.WWWAuthenticate] = "Bearer";
                    await ErrorAsync(context, 401, "credentialRequired", ResourceManagerErrorMessages.HttpCredentialRequired).ConfigureAwait(false);
                    return;
                }

                client = _manager.AsCaller(authorization[7..].TrimStart());
            }

            if (context.TryGetRouteValues(out var routeValues) && routeValues!.TryGetValue("tenant", out var value) &&
                value is string tenant && !string.Equals(tenant, _manager.Context.Tenant.Name.Value, StringComparison.Ordinal))
            {
                throw new ResourceNotDeployedException(string.Format(CultureInfo.CurrentCulture,
                    ResourceManagerErrorMessages.HttpWrongTenant, tenant));
            }

            context.Items[callerItem] = client;
            await next(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestCancelled.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var (status, code) = exception switch
            {
                ResourceRevisionConflictException => (409, ResourceManagerHttpProtocol.RevisionConflict),
                ResourceRequestRefusedException => (400, ResourceManagerHttpProtocol.Refused),
                ResourceNotDeployedException => (404, ResourceManagerHttpProtocol.DeploymentMissing),
                ResourceAccessDeniedException => (403, ResourceManagerHttpProtocol.AccessDenied),
                ResourceDocumentInvalidException => (400, ResourceManagerHttpProtocol.InvalidDocument),
                ResourceRequestInvalidException => (400, ResourceManagerHttpProtocol.Argument),
                _ => (500, "serverError")
            };
            var message = status == 500 ? ResourceManagerErrorMessages.HttpServerError : exception.Message;
            await ErrorAsync(context, status, code, message).ConfigureAwait(false);
        }
    }

    private async Task DeployAsync(IHttpContext context)
    {
        var application = GetApplication(context);
        ResourceModel model;
        try
        {
            model = await ResourceModelSerializer.Default.DeserializeResourceModelAsync(
                context.Request.Body, context.RequestCancelled).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new ResourceDocumentInvalidException(exception.Message, exception);
        }
        if (model.Application != application)
        {
            throw new ResourceRequestInvalidException(ResourceManagerErrorMessages.HttpApplicationMismatch);
        }

        var result = await GetClient(context).DeployAsync(model, context.RequestCancelled).ConfigureAwait(false);
        await RespondAsync(context, ResultStatus(result.Diagnostics), result, _json.ResourceDeployResult).ConfigureAwait(false);
    }

    private static async Task ListAsync(IHttpContext context)
    {
        var result = await GetClient(context).GetApplicationsAsync(context.RequestCancelled).ConfigureAwait(false);
        await RespondAsync(context, 200, result, _json.IReadOnlyListResourceApplicationSummary).ConfigureAwait(false);
    }

    private async Task ReadApplicationAsync(IHttpContext context)
    {
        var result = await GetClient(context).GetApplicationAsync(GetApplication(context), context.RequestCancelled).ConfigureAwait(false);
        await RespondAsync(context, 200, result, _json.ResourceApplicationResult).ConfigureAwait(false);
    }

    private async Task ReadResourceAsync(IHttpContext context)
    {
        var result = await GetClient(context).GetResourceAsync(GetAddress(context), context.RequestCancelled).ConfigureAwait(false);
        var resource = await ResourceManagerHttpProtocol.WriteResourceAsync(result.Resource, context.RequestCancelled).ConfigureAwait(false);
        var document = new ResourceReadDocument(result.Revision, resource);
        await RespondAsync(context, 200, document, _json.ResourceReadDocument).ConfigureAwait(false);
    }

    private async Task ChangeAsync(IHttpContext context)
    {
        var address = GetAddress(context);
        var document = await ReadBodyAsync(context, _json.ResourceChangeDocument).ConfigureAwait(false);

        var pending = GetClient(context) is CallerResourceManagerClient caller
            ? caller.ChangeAsync(address, document, context.RequestCancelled)
            : _manager.ChangeAsync(address, document, context.RequestCancelled);
        var result = await pending.ConfigureAwait(false);
        await RespondAsync(context, ResultStatus(result.Diagnostics), result, _json.ResourceChangeResult).ConfigureAwait(false);
    }

    private async Task ActAsync(IHttpContext context)
    {
        var address = GetAddress(context);
        var verb = RouteValue(context, "verb");
        var document = await ReadBodyAsync(context, _json.ResourceActionDocument).ConfigureAwait(false);

        var pending = GetClient(context) is CallerResourceManagerClient caller
            ? caller.InvokeActionAsync(address, verb, document, context.RequestCancelled)
            : _manager.InvokeActionAsync(address, verb, document, context.RequestCancelled);
        var result = await pending.ConfigureAwait(false);
        await (result switch
        {
            ResourceManagerError error => ErrorAsync(context, 422, error.Code, error.Message),
            ResourceActionResult output => RespondAsync(context, 200,
                new ResourceActionResultDocument(WriteActionOutput(address, verb, output.Output)), _json.ResourceActionResultDocument)
        }).ConfigureAwait(false);
    }

    private JsonElement WriteActionOutput(ResourceAddress address, string verb, object? output)
    {
        if (_manager.Context.Actions.TryGetAction(address.Resource.Category, verb, out var action) &&
            action.WriteOutput is { } write)
        {
            return ResourceManagerHttpProtocol.WriteDocument(writer => write(writer, output!));
        }
        return ResourceManagerHttpProtocol.WriteValue(output);
    }

    private static IResourceManagerClient GetClient(IHttpContext context)
        => (IResourceManagerClient)context.Items[callerItem]!;

    private ApplicationId GetApplication(IHttpContext context)
        => ReadId(() => new ApplicationId(_manager.Context.Tenant, RouteValue(context, "application")));

    private ResourceAddress GetAddress(IHttpContext context)
    {
        var application = GetApplication(context);
        var resource = ReadId(() => new ResourceId(RouteValue(context, "name"),
            new ResourceCategory(RouteValue(context, "namespace"), RouteValue(context, "type"))));
        return new ResourceAddress(application, resource);
    }

    private static T ReadId<T>(Func<T> create)
    {
        try
        {
            return create();
        }
        catch (ResourceRequestInvalidException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            throw new ResourceRequestInvalidException(exception);
        }
        catch (FormatException exception)
        {
            throw new ResourceRequestInvalidException(exception.Message, exception);
        }
    }

    private static string RouteValue(IHttpContext context, string key)
        => context.TryGetRouteValues(out var values) && values!.TryGetValue(key, out var value) && value is string text
            ? text
            : throw new ResourceRequestInvalidException(ResourceManagerErrorMessages.HttpPathSegmentMissing);

    private static async ValueTask<T> ReadBodyAsync<T>(IHttpContext context, JsonTypeInfo<T> type)
    {
        try
        {
            return await ResourceManagerHttpProtocol.ReadAsync(context.Request.Body, type, context.RequestCancelled).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new ResourceDocumentInvalidException(exception.Message, exception);
        }
    }

    private static int ResultStatus(IReadOnlyList<ResourceDiagnostic> diagnostics)
        => diagnostics.Any(static diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error) ? 422 : 200;

    private static Task ErrorAsync(IHttpContext context, int status, string code, string message)
        => RespondAsync(context, status, new ResourceErrorDocument(code, message), _json.ResourceErrorDocument);

    private static Task RespondAsync<T>(IHttpContext context, int status, T value, JsonTypeInfo<T> type)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, type);
        context.Response.StatusCode = (HttpStatusCode)status;
        context.Response.Headers[HttpHeaderKey.ContentType] = "application/json";
        context.Response.Headers[HttpHeaderKey.ContentLength] = data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return context.Response.Body.WriteAsync(data.AsMemory(), context.RequestCancelled).AsTask();
    }
}
