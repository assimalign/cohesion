using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Registers networking resources and their prerequisites with a model builder.
/// </summary>
public sealed class NetworkingSection
{
    private readonly IResourceModelBuilder _builder;

    internal NetworkingSection(IResourceModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _builder = builder;
    }

    /// <summary>
    /// Declares a gateway with named listeners.
    /// </summary>
    public IResourceModelBuilder AddGateway(ResourceName name, IReadOnlyDictionary<string, GatewayListener> listeners) =>
        _builder.AddResource(new GatewayResource(name, listeners));

    /// <summary>
    /// Declares a gateway configured from the model context.
    /// </summary>
    public IResourceModelBuilder AddGateway(Func<IResourceModelContext, GatewayResource> configure) =>
        _builder.AddResource(configure);

    /// <summary>
    /// Declares a gateway for outbound traffic.
    /// </summary>
    public IResourceModelBuilder AddEgressGateway(ResourceName name) =>
        _builder.AddResource(new EgressGatewayResource(name));

    /// <summary>
    /// Declares an exposure configured from the model context.
    /// </summary>
    public IResourceModelBuilder AddExposure(Func<IResourceModelContext, ExposureResource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return _builder.AddResource(context =>
        {
            var exposure = configure(context);
            ArgumentNullException.ThrowIfNull(exposure);
            RequireLocalResource(context, exposure.Target);
            if (exposure.GatewayReference is { } gateway)
            {
                RequireGateway(context, gateway);
                var host = NetworkingHost.Normalize(exposure.Host);
                var path = exposure.Path ?? "/";
                if (context.Resources.OfType<ExposureResource>().Any(candidate =>
                    candidate.GatewayReference is { } existing &&
                    existing.Resource.Id == gateway.Resource.Id &&
                    existing.Tenant == gateway.Tenant &&
                    existing.Application == gateway.Application &&
                    NetworkingHost.Normalize(candidate.Host) == host &&
                    (candidate.Path ?? "/") == path))
                {
                    throw new InvalidOperationException(
                        $"Gateway '{gateway.Resource.Id}' already has a route for '{path}' with the same host.");
                }
            }

            return exposure;
        });
    }

    /// <summary>
    /// Declares a rule configured from the model context.
    /// </summary>
    public IResourceModelBuilder AddEgressRule(Func<IResourceModelContext, EgressRuleResource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return _builder.AddResource(context =>
        {
            var rule = configure(context);
            ArgumentNullException.ThrowIfNull(rule);
            RequireLocalResource(context, rule.From);
            RequireGateway(context, rule.ThroughReference);
            return rule;
        });
    }

    private static void RequireGateway<TGateway>(IResourceModelContext context, NetworkingGatewayReference<TGateway> gateway)
        where TGateway : Resource
    {
        if (gateway.Application is null)
        {
            RequireLocalResource(context, gateway.Resource);
            return;
        }

        if (!context.RemoteModels.Any(model =>
            model.Tenant.Id == gateway.Tenant &&
            model.Application.Id == gateway.Application &&
            model.Entries.Any(entry => ReferenceEquals(entry.Resource, gateway.Resource))))
        {
            throw new InvalidOperationException(
                $"Gateway '{gateway.Resource.Id}' does not belong to a model imported from '{gateway.Tenant}/{gateway.Application}'.");
        }
    }

    private static void RequireLocalResource(IResourceModelContext context, IResource resource)
    {
        var local = context.Require(resource.Id);
        if (!ReferenceEquals(local, resource))
        {
            throw new InvalidOperationException(
                $"Use the resource '{resource.Id}' declared in the model as the networking reference.");
        }
    }
}
