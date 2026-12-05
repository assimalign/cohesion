using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The typed desired resources and their apply prerequisites for one application.
/// </summary>
public sealed class ResourceModel : IResourceModel
{
    public ResourceModel(TenantInfo tenant, ApplicationInfo application, IReadOnlyList<ResourceModelEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(entries);
        Tenant = tenant;
        Application = application;
        Entries = Array.AsReadOnly<ResourceModelEntry>([.. entries]);
    }

    public TenantInfo Tenant { get; }
    public ApplicationInfo Application { get; }
    public IReadOnlyList<ResourceModelEntry> Entries { get; }

    IReadOnlyList<IResourceModelEntry> IResourceModel.Entries => Entries;
}
