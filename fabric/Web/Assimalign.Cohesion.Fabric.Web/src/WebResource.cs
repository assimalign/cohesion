using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Represents a Web application and its desired settings.
/// </summary>
public sealed class WebResource : ProgramResource<WebResourceProperties> //, IResourceWithActions
{
    /// <summary>
    /// Creates a Web resource with default properties.
    /// </summary>
    /// <param name="name">The resource name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public WebResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.WebApp;
        Properties = new WebResourceProperties();
    }

    /// <summary>
    /// Gets the model ID of a Web resource with the supplied name.
    /// </summary>
    /// <param name="name">The resource name.</param>
    /// <returns>The resource ID.</returns>
    public static ResourceId GetId(ResourceName name) => new(name, ResourceCategory.WebApp);

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }





    ///// <summary>
    ///// Gets the actions exposed for this Web resource.
    ///// </summary>
    //public List<ResourceActionDefinition> Actions { get; } = [];

    //IReadOnlyList<ResourceActionDefinition> IResourceWithActions.Actions => Actions;

    ///// <summary>
    ///// Gets the resource ID used for a Web resource with the supplied name.
    ///// </summary>
    ///// <param name="name">The name of the Web resource.</param>
    ///// <returns>The typed resource ID.</returns>
    //public static ResourceId GetId(ResourceName name)
    //{
    //    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    //    return GetResourceId(_category, name);
    //}

    ///// <summary>
    ///// Creates a reference to this resource's base URL in the given application.
    ///// </summary>
    ///// <param name="tenant">The owning application's tenant.</param>
    ///// <param name="application">The owning application's name.</param>
    ///// <returns>The typed output reference.</returns>
    //public ResourceValue<Uri> ReferenceUrl(TenantName tenant, ApplicationName application)
    //    => CreateUrlReference(tenant, application, Id);

    ///// <summary>
    ///// Creates a reference to the base URL of a Web resource in the given application.
    ///// </summary>
    ///// <param name="tenant">The owning application's tenant.</param>
    ///// <param name="application">The owning application's name.</param>
    ///// <param name="name">The name of the Web resource.</param>
    ///// <returns>The typed output reference.</returns>
    //public static ResourceValue<Uri> ReferenceUrl(TenantName tenant, ApplicationName application, ResourceName name)
    //    => CreateUrlReference(tenant, application, GetId(name));

    //private static ResourceValue<Uri> CreateUrlReference(TenantName tenant, ApplicationName application, ResourceId id)
    //{
    //    ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
    //    ArgumentException.ThrowIfNullOrWhiteSpace(application);
    //    return new ResourceValue<Uri>.Output(new ResourceOutputReference(tenant, application, id, "url"));
    //}
}
