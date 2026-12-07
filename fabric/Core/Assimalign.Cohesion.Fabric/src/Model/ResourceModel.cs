using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The typed desired resources and their apply prerequisites for one application.
/// </summary>
public sealed class ResourceModel : IResourceModel
{
    public ResourceModel(ApplicationId application, IReadOnlyList<ResourceDefinition> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(application.Value, nameof(application));
        ArgumentNullException.ThrowIfNull(entries);
        Application = application;
        Definitions = Array.AsReadOnly<ResourceDefinition>([.. entries]);
    }

    public TenantId Tenant => Application.Tenant;
    public ApplicationId Application { get; }
    public IReadOnlyList<ResourceDefinition> Definitions { get; }

    IReadOnlyList<IResourceDefinition> IResourceModel.Definitions => Definitions;
}
