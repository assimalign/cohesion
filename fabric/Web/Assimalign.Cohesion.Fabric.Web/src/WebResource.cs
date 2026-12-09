using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Represents a Web application and its desired settings.
/// </summary>
public sealed class WebResource : ProgramResource<WebResourceProperties>, IResourceReadable<WebResource> //, IResourceWithActions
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

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <inheritdoc />
    static ResourceCategory IResourceReadable<WebResource>.Category => ResourceCategory.WebApp;

    /// <inheritdoc />
    static WebResource IResourceReadable<WebResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var web = new WebResource(address.Resource.Name);
        var properties = web.Properties;
        if (reader.TryReadProperty("program", out var program) && !program.IsNull)
        {
            properties.Program = new ProgramInfo
            {
                ProjectPath = program.ReadString("projectPath"),
                AssemblyName = program.ReadString("assemblyName"),
                Image = program.ReadString("image"),
            };
        }
        if (reader.TryReadProperty("cors", out var cors) && !cors.IsNull &&
            cors.TryReadProperty("allowedOrigins", out var origins) && !origins.IsNull)
        {
            foreach (var origin in origins.ReadItems())
            {
                properties.Cors.AllowedOrigins.Add(origin.ReadString());
            }
        }
        properties.UpstreamUrl = reader.ReadValue("upstreamUrl", static value => new Uri(value.ReadString(), UriKind.RelativeOrAbsolute));
        return web;
    }

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
        writer.WriteStartObject("program");
        writer.WriteString("projectPath", Properties.Program.ProjectPath);
        writer.WriteString("assemblyName", Properties.Program.AssemblyName);
        if (!string.IsNullOrWhiteSpace(Properties.Program.Image))
        {
            writer.WriteString("image", Properties.Program.Image);
        }
        writer.WriteEndObject();
        writer.WriteStartObject("cors");
        writer.WriteStartArray("allowedOrigins");
        foreach (var origin in Properties.Cors.AllowedOrigins)
        {
            writer.WriteString(origin);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteValue("upstreamUrl", Properties.UpstreamUrl, static (target, url) => target.WriteString(url.OriginalString));
    }

    /// <inheritdoc />
    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new WebResourceDefinition(this, dependsOn);

    /// <summary>
    /// Creates a reference to this resource's base URL in the given application.
    /// </summary>
    /// <param name="tenant">The owning application's tenant.</param>
    /// <param name="application">The owning application's name.</param>
    /// <returns>The typed output reference.</returns>
    /// <exception cref="ArgumentException"><paramref name="tenant"/> or <paramref name="application"/> is empty or whitespace.</exception>
    public ResourceValue<Uri> ReferenceUrl(TenantName tenant, ApplicationName application)
        => CreateUrlReference(tenant, application, Id);

    /// <summary>
    /// Creates a reference to the base URL of a Web resource in the given application.
    /// </summary>
    /// <param name="tenant">The owning application's tenant.</param>
    /// <param name="application">The owning application's name.</param>
    /// <param name="name">The name of the Web resource.</param>
    /// <returns>The typed output reference.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="tenant"/>, <paramref name="application"/> or <paramref name="name"/> is empty or whitespace.
    /// </exception>
    public static ResourceValue<Uri> ReferenceUrl(TenantName tenant, ApplicationName application, ResourceName name)
        => CreateUrlReference(tenant, application, ResourceId.GetWebAppId(name));

    private static ResourceValue<Uri> CreateUrlReference(TenantName tenant, ApplicationName application, ResourceId id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(application);
        return new ResourceValue<Uri>.Output(new ResourceOutputReference(tenant, application, id, "url"));
    }
}
