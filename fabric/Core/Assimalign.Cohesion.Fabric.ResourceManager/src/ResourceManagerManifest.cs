using System;
using System.Collections.Generic;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>An application manifest ordered for ResourceManager application.</summary>
public sealed class ResourceManagerManifest
{
    private ResourceManagerManifest(IReadOnlyList<IResource> applyOrder)
    {
        ApplyOrder = applyOrder;
    }

    /// <summary>Gets the resources in dependency order.</summary>
    public IReadOnlyList<IResource> ApplyOrder { get; }

    /// <summary>Validates the manifest and visits each resource's prerequisites before that resource.</summary>
    /// <param name="manifest">The typed manifest in declaration order.</param>
    /// <returns>The resources ordered for application.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A resource is absent or duplicated, a prerequisite is undeclared, or the graph contains a cycle.</exception>
    public static ResourceManagerManifest Create(ApplicationManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var entries = manifest.Entries;
        var indices = new Dictionary<ResourceId, int>(entries.Count);
        for (var index = 0; index < entries.Count; index++)
        {
            var resource = entries[index]?.Resource;
            if (resource is null)
            {
                throw new ArgumentException(ErrorMessages.ManifestResourceMissing, nameof(manifest));
            }
            if (!indices.TryAdd(resource.Id, index))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ManifestResourceDuplicate,
                    resource.Id), nameof(manifest));
            }
        }

        var prerequisites = new List<int>?[entries.Count];
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.Requires.Count == 0)
            {
                continue;
            }

            var prerequisiteIndices = new List<int>(entry.Requires.Count);
            foreach (var prerequisite in entry.Requires)
            {
                if (!indices.TryGetValue(prerequisite, out var prerequisiteIndex))
                {
                    throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ManifestDependencyEndpointMissing,
                        entry.Resource.Id, prerequisite), nameof(manifest));
                }
                prerequisiteIndices.Add(prerequisiteIndex);
            }
            prerequisiteIndices.Sort();
            prerequisites[index] = prerequisiteIndices;
        }

        var order = new List<IResource>(entries.Count);
        var states = new VisitState[entries.Count];
        var pending = new Stack<(int Index, bool Complete)>();
        for (var index = 0; index < entries.Count; index++)
        {
            pending.Push((index, false));
            while (pending.TryPop(out var visit))
            {
                var resourceIndex = visit.Index;
                if (visit.Complete)
                {
                    states[resourceIndex] = VisitState.Applied;
                    order.Add(entries[resourceIndex].Resource);
                    continue;
                }
                if (states[resourceIndex] == VisitState.Applied)
                {
                    continue;
                }
                if (states[resourceIndex] == VisitState.Visiting)
                {
                    throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ManifestDependencyCycle,
                        entries[resourceIndex].Resource.Id), nameof(manifest));
                }

                states[resourceIndex] = VisitState.Visiting;
                pending.Push((resourceIndex, true));

                if (prerequisites[resourceIndex] is { } dependencies)
                {
                    for (var prerequisite = dependencies.Count - 1; prerequisite >= 0; prerequisite--)
                    {
                        pending.Push((dependencies[prerequisite], false));
                    }
                }
            }
        }

        return new ResourceManagerManifest(order.AsReadOnly());
    }

    private enum VisitState
    {
        Unvisited,
        Visiting,
        Applied,
    }
}
