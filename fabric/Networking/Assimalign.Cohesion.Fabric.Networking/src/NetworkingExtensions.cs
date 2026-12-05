using System;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Adds networking declarations and typed resource lookups to Fabric models.
/// </summary>
public static class NetworkingExtensions
{
    extension(IResourceModelBuilder builder)
    {
        /// <summary>
        /// Gets the section for networking resource declarations.
        /// </summary>
        public NetworkingSection Networking => new(builder);
    }

    extension(IResourceModel model)
    {
        /// <summary>
        /// Gets a gateway by its ID in this model.
        /// </summary>
        public GatewayResource GetGateway(ResourceId id) => GetResource<GatewayResource>(model, id);

        /// <summary>
        /// Gets an egress gateway by its ID in this model.
        /// </summary>
        public EgressGatewayResource GetEgressGateway(ResourceId id) => GetResource<EgressGatewayResource>(model, id);

        /// <summary>
        /// References an imported gateway with its tenant and application.
        /// </summary>
        public NetworkingGatewayReference<GatewayResource> GetGatewayReference(ResourceId id) =>
            new(GetResource<GatewayResource>(model, id), model.Tenant.Id, model.Application.Id);

        /// <summary>
        /// References an imported egress gateway with its tenant and application.
        /// </summary>
        public NetworkingGatewayReference<EgressGatewayResource> GetEgressGatewayReference(ResourceId id) =>
            new(GetResource<EgressGatewayResource>(model, id), model.Tenant.Id, model.Application.Id);
    }

    private static TResource GetResource<TResource>(IResourceModel model, ResourceId id) where TResource : IResource
    {
        ArgumentNullException.ThrowIfNull(model);
        var entry = model.Entries.FirstOrDefault(entry => entry.Resource.Id == id);
        return entry?.Resource switch
        {
            TResource resource => resource,
            null => throw new InvalidOperationException($"Application '{model.Application.Name}' does not declare '{id}'."),
            _ => throw new InvalidOperationException($"Resource '{id}' is not a {typeof(TResource).Name}.")
        };
    }
}
