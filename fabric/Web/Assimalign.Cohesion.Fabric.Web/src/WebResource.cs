using System;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>Represents a Web application and its desired settings.</summary>
public sealed class WebResource : ProgramResource
{
    private static readonly ResourceCategory _category = new("Cohesion.Web", "App");

    /// <summary>Creates a project-backed Web resource with optional settings.</summary>
    /// <param name="name">The resource name.</param>
    /// <param name="projectPath">The path to the Web program project.</param>
    /// <param name="assemblyName">The Web program assembly name, when known.</param>
    /// <param name="settings">The desired Web settings.</param>
    public WebResource(ResourceName name, string projectPath, string? assemblyName = null, WebResourceSettings? settings = null)
        : base(name, _category, projectPath, assemblyName)
    {
        Settings = settings ?? new WebResourceSettings();
    }

    /// <summary>Gets the desired settings for the Web application.</summary>
    public WebResourceSettings Settings { get; }

    /// <summary>Gets the resource ID used for a Web resource with the supplied name.</summary>
    /// <param name="name">The name of the Web resource.</param>
    /// <returns>The typed resource ID.</returns>
    public static ResourceId GetId(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return GetResourceId(_category, name);
    }

    /// <summary>Creates a reference to this resource's base URL in the given application.</summary>
    /// <param name="tenant">The owning application's tenant.</param>
    /// <param name="application">The owning application's name.</param>
    /// <returns>The typed output reference.</returns>
    public ResourceValue<Uri> ReferenceUrl(TenantName tenant, ApplicationName application)
        => CreateUrlReference(tenant, application, Id);

    /// <summary>Creates a reference to the base URL of a Web resource in the given application.</summary>
    /// <param name="tenant">The owning application's tenant.</param>
    /// <param name="application">The owning application's name.</param>
    /// <param name="name">The name of the Web resource.</param>
    /// <returns>The typed output reference.</returns>
    public static ResourceValue<Uri> ReferenceUrl(TenantName tenant, ApplicationName application, ResourceName name)
        => CreateUrlReference(tenant, application, GetId(name));

    private static ResourceValue<Uri> CreateUrlReference(TenantName tenant, ApplicationName application, ResourceId id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(application);
        return new ResourceValue<Uri>.Output(new ResourceOutputReference(tenant, application, id, "url"));
    }
}
