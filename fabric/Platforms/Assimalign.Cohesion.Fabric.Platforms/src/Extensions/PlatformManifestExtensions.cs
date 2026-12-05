using System;
using System.Collections.Generic;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric.Platforms;

/// <summary>
/// Provides target selection for manifests with platform resources.
/// </summary>
public static class PlatformManifestExtensions
{
    extension(ResourceModel manifest)
    {
        /// <summary>
        /// Selects portable resources and resources for the requested platform in declaration order.
        /// </summary>
        /// <param name="platform">The target platform, or <see langword="null"/> for portable resources only.</param>
        /// <returns>A manifest containing the selected resource graph.</returns>
        /// <exception cref="ArgumentNullException">The manifest is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">A platform is invalid, a resource is missing, or its ID is duplicated.</exception>
        public ResourceModel SelectPlatform(PlatformName? platform = null)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            if (platform is PlatformName selectedPlatform)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(selectedPlatform.Value, nameof(platform));
            }

            var entries = new List<ResourceModelEntry>(manifest.Entries.Count);
            var resourceIds = new HashSet<ResourceId>();
            foreach (var entry in manifest.Entries)
            {
                if (entry?.Resource is not IResource resource)
                {
                    throw new ArgumentException(ErrorMessages.ManifestResourceMissing, nameof(manifest));
                }
                if (!resourceIds.Add(resource.Id))
                {
                    throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ManifestResourceDuplicate,
                        resource.Id), nameof(manifest));
                }
                if (resource is IPlatformResource platformResource)
                {
                    var resourcePlatform = platformResource.Platform;
                    ArgumentException.ThrowIfNullOrWhiteSpace(resourcePlatform.Value, nameof(manifest));
                    if (!platform.HasValue || !resourcePlatform.Equals(platform.Value))
                    {
                        continue;
                    }
                }

                entries.Add(entry);
            }

            return new ResourceModel(manifest.Tenant, manifest.Application, entries);
        }
    }
}
