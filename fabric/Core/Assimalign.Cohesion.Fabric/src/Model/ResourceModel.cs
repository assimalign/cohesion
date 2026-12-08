using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The typed desired resources and their apply prerequisites for one application.
/// </summary>
public sealed class ResourceModel : IResourceModel
{
    /// <summary>
    /// Creates the model of an application from its resource definitions.
    /// </summary>
    /// <param name="application">The application the model describes.</param>
    /// <param name="entries">The resource definitions. The model keeps a copy of the list.</param>
    /// <exception cref="ArgumentException"><paramref name="application"/> has no value.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is <see langword="null"/>.</exception>
    public ResourceModel(ApplicationId application, IReadOnlyList<ResourceDefinition> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(application.Value, nameof(application));
        ArgumentNullException.ThrowIfNull(entries);
        Application = application;
        Definitions = Array.AsReadOnly<ResourceDefinition>([.. entries]);
    }

    /// <inheritdoc />
    public TenantId Tenant => Application.Tenant;

    /// <inheritdoc />
    public ApplicationId Application { get; }

    /// <summary>
    /// Gets the resource definitions of the application.
    /// </summary>
    public IReadOnlyList<ResourceDefinition> Definitions { get; }

    IReadOnlyList<IResourceDefinition> IResourceModel.Definitions => Definitions;
}
