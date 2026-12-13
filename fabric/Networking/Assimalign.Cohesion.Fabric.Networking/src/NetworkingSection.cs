using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.Networking.Internal;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Registers networking resources and their prerequisites with a model builder.
/// </summary>
/// <remarks>
/// The section checks only what needs the model: that the resources an exposure or a rule refers to are declared, that
/// a gateway has the expected type, that a remote gateway belongs to a model imported from its application, and that a
/// gateway has one route per host and path. The rules of each resource on its own are reported by its definition when
/// the model is admitted.
/// </remarks>
public sealed class NetworkingSection
{
    private readonly ResourceModelBuilder _builder;

    internal NetworkingSection(ResourceModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _builder = builder;
    }

    /// <summary>
    /// Declares a gateway with named listeners.
    /// </summary>
    /// <param name="name">The gateway name.</param>
    /// <param name="listeners">The listeners by name. They are copied into the gateway's properties.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="listeners"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public ResourceModelBuilder AddGateway(ResourceName name, IReadOnlyDictionary<string, GatewayListener> listeners)
    {
        ArgumentNullException.ThrowIfNull(listeners);
        var gateway = new GatewayResource(name);
        foreach (var (listenerName, listener) in listeners)
        {
            gateway.Properties.Listeners.Add(listenerName, listener);
        }
        return _builder.AddResource(gateway);
    }

    /// <summary>
    /// Declares a gateway configured from the model context.
    /// </summary>
    /// <param name="configure">Creates the gateway when the model builds.</param>
    /// <returns>The builder.</returns>
    public ResourceModelBuilder AddGateway(Func<ResourceModelContext, GatewayResource> configure) =>
        _builder.AddResource(configure);

    /// <summary>
    /// Declares a gateway for outbound traffic.
    /// </summary>
    /// <param name="name">The gateway name.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public ResourceModelBuilder AddEgressGateway(ResourceName name) =>
        _builder.AddResource(new EgressGatewayResource(name));

    /// <summary>
    /// Declares an exposure configured from the model context.
    /// </summary>
    /// <param name="configure">Creates the exposure when the model builds.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// When the model builds, the target and a local gateway are required, which records them as prerequisites. A
    /// second route on the same gateway with the same host and path throws <see cref="InvalidOperationException"/>.
    /// </remarks>
    public ResourceModelBuilder AddExposure(Func<ResourceModelContext, ExposureResource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return _builder.AddResource(context =>
        {
            var exposure = configure(context);
            ArgumentNullException.ThrowIfNull(exposure);
            var properties = exposure.Properties;
            Require(context, properties.Target);
            if (properties.Gateway is { } gateway)
            {
                RequireGateway(context, gateway);
                var scope = gateway.Application?.Value ?? context.Scope.GetPath();
                var host = NetworkingHost.Normalize(properties.Host);
                var path = properties.Path ?? "/";
                if (context.Resources.OfType<ExposureResource>().Any(candidate =>
                    candidate.Properties.Gateway is { } other &&
                    other.Id == gateway.Id && (other.Application?.Value ?? context.Scope.GetPath()) == scope &&
                    NetworkingHost.Normalize(candidate.Properties.Host) == host &&
                    (candidate.Properties.Path ?? "/") == path))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        NetworkingErrorMessages.RouteDuplicate, gateway.Id, DescribeHost(properties.Host), path));
                }
            }
            return exposure;
        });
    }

    /// <summary>
    /// Declares a rule configured from the model context.
    /// </summary>
    /// <param name="configure">Creates the rule when the model builds.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <remarks>When the model builds, the source and a local egress gateway are required, which records them as prerequisites.</remarks>
    public ResourceModelBuilder AddEgressRule(Func<ResourceModelContext, EgressRuleResource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return _builder.AddResource(context =>
        {
            var rule = configure(context);
            ArgumentNullException.ThrowIfNull(rule);
            Require(context, rule.Properties.From);
            if (rule.Properties.Through is { } through)
            {
                RequireGateway(context, through);
            }
            return rule;
        });
    }

    // An ID that is not set is left to the definition, which reports it.
    private static void Require(ResourceModelContext context, ResourceId id)
    {
        if (!string.IsNullOrWhiteSpace(id.Value))
        {
            context.Require(id);
        }
    }

    private static string DescribeHost(ResourceValue<string>? host) => host switch
    {
        ResourceValue<string>.Literal literal => string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.RouteHostLiteral, literal.Value),
        ResourceValue<string>.Output { Reference: var reference } => string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.RouteHostOutput,
            reference.OutputName, new ResourceAddress(new ApplicationId(new TenantId(reference.Tenant), reference.Application), reference.Resource)),
        _ => NetworkingErrorMessages.RouteHostNone,
    };

    private static void RequireGateway<TGateway>(ResourceModelContext context, NetworkingGatewayReference<TGateway> gateway)
        where TGateway : Resource
    {
        // A reference that names the application being built is local.
        if (gateway.Application is not { } application || application.Value == context.Scope.GetPath())
        {
            if (context.Require(gateway.Id) is not TGateway)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    NetworkingErrorMessages.ResourceTypeMismatch, gateway.Id, typeof(TGateway).Name));
            }
            return;
        }
        if (!context.RemoteModels.Any(model =>
            model.Scope.GetPath() == application.Value &&
            model.Definitions.Any(entry => entry.Resource.Id == gateway.Id && entry.Resource is TGateway)))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                NetworkingErrorMessages.RemoteGatewayMissing, gateway.Id, application));
        }
    }
}
