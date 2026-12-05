using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Web.Internal;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Looks up Web resources declared in an application manifest.
/// </summary>
public sealed class WebManifestSection
{
    private readonly IResourceModel _manifest;

    internal WebManifestSection(IResourceModel manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        _manifest = manifest;
    }

    /// <summary>
    /// Gets a Web resource by its ID within the manifest.
    /// </summary>
    /// <param name="id">The ID of the Web resource to find.</param>
    /// <returns>The Web resource declared in the manifest.</returns>
    /// <exception cref="ArgumentException">The resource ID is empty or whitespace.</exception>
    /// <exception cref="KeyNotFoundException">The manifest has no resource with the supplied ID.</exception>
    /// <exception cref="InvalidOperationException">The ID names multiple resources or a resource of another type.</exception>
    public WebResource Get(ResourceId id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id.Value, nameof(id));
        IResource? resource = null;
        foreach (var entry in _manifest.Entries)
        {
            if (entry?.Resource is not { } candidate || !candidate.Id.Equals(id))
            {
                continue;
            }

            if (resource is not null)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    WebErrorMessages.ManifestResourceDuplicate, id));
            }
            resource = candidate;
        }

        return resource switch
        {
            WebResource web => web,
            null => throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture,
                WebErrorMessages.ManifestResourceMissing, id)),
            _ => throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                WebErrorMessages.ManifestResourceTypeMismatch, id, resource.GetType().Name)),
        };
    }
}
