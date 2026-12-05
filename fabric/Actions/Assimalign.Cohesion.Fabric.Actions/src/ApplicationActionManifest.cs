using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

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
        foreach (var entry in manifest.Entries)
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
}
