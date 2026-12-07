using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.Actions;

/// <summary>
/// An application manifest with the action definitions it exposes at publication.
/// </summary>
public sealed class ApplicationActionManifest
{
    private ApplicationActionManifest(ResourceModel manifest,
        IReadOnlyDictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>> actions)
    {
        Manifest = manifest;
        Actions = actions;
    }

    /// <summary>
    /// Gets the application manifest being published.
    /// </summary>
    public ResourceModel Manifest { get; }

    /// <summary>
    /// Gets the exposed action definitions by resource ID.
    /// </summary>
    public IReadOnlyDictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>> Actions { get; }

    /// <summary>
    /// Snapshots the exposed actions on the resources in the manifest.
    /// </summary>
    /// <param name="manifest">The application manifest to publish.</param>
    /// <returns>The manifest and its read-only action catalog.</returns>
    public static ApplicationActionManifest Create(ResourceModel manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var actions = new Dictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>>();
        foreach (var entry in manifest.Definitions)
        {
            ArgumentNullException.ThrowIfNull(entry, nameof(manifest));
            if (entry.Resource is not IResourceWithActions resource)
            {
                continue;
            }

            var declared = resource.Actions;
            ArgumentNullException.ThrowIfNull(declared, nameof(manifest));
            if (declared.Count == 0)
            {
                continue;
            }

            ResourceActionDefinition[] snapshot = [.. declared];
            foreach (var action in snapshot)
            {
                ArgumentNullException.ThrowIfNull(action, nameof(manifest));
            }
            actions.Add(resource.Id, Array.AsReadOnly(snapshot));
        }

        return new ApplicationActionManifest(manifest,
            new ReadOnlyDictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>>(actions));
    }

    /// <summary>
    /// Snapshots action definitions declared beside the manifest, keyed by resource ID.
    /// </summary>
    /// <param name="manifest">The application manifest to publish.</param>
    /// <param name="actions">The action definitions each resource exposes, keyed by the resource ID.</param>
    /// <returns>The manifest and its read-only action catalog.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="manifest"/>, <paramref name="actions"/>, a definition list, or a definition is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">A key names no resource in <paramref name="manifest"/>.</exception>
    /// <remarks>
    /// The resources themselves carry no actions in this form. Resources with an empty list are omitted.
    /// </remarks>
    public static ApplicationActionManifest Create(ResourceModel manifest,
        IReadOnlyDictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>> actions)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(actions);
        var resources = new HashSet<ResourceId>(manifest.Definitions.Select(static entry => entry.Resource.Id));
        var snapshots = new Dictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>>(actions.Count);
        foreach (var (resourceId, declared) in actions)
        {
            if (!resources.Contains(resourceId))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ActionResourceMissing,
                    resourceId), nameof(actions));
            }

            ArgumentNullException.ThrowIfNull(declared, nameof(actions));
            if (declared.Count == 0)
            {
                continue;
            }

            ResourceActionDefinition[] snapshot = [.. declared];
            foreach (var action in snapshot)
            {
                ArgumentNullException.ThrowIfNull(action, nameof(actions));
            }
            snapshots.Add(resourceId, Array.AsReadOnly(snapshot));
        }

        return new ApplicationActionManifest(manifest,
            new ReadOnlyDictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>>(snapshots));
    }
}
