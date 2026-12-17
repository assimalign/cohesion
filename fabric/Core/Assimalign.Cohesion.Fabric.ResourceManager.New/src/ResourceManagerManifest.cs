using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A deployment manifest ordered by local prerequisites and output references.
/// </summary>
public sealed class ResourceManagerManifest
{
    private ResourceManagerManifest(List<ResourceDefinition> applyEntries)
    {
        ApplyEntries = applyEntries.AsReadOnly();
        ApplyOrder = Array.AsReadOnly<Resource>([.. applyEntries.Select(static entry => entry.Resource)]);
    }

    /// <summary>
    /// Gets the manifest entries in dependency order.
    /// </summary>
    public IReadOnlyList<ResourceDefinition> ApplyEntries { get; }

    /// <summary>
    /// Gets the resources in dependency order.
    /// </summary>
    public IReadOnlyList<Resource> ApplyOrder { get; }

    /// <summary>
    /// Visits each resource's prerequisites before the resource itself.
    /// </summary>
    /// <param name="manifest">The typed manifest in declaration order.</param>
    /// <param name="outputs">Local output prerequisites discovered in resource documents.</param>
    /// <returns>The resources ordered for application.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A resource is absent or duplicated, a prerequisite is absent, or the graph contains a cycle.</exception>
    public static ResourceManagerManifest Create(ResourceModel manifest,
        IReadOnlyDictionary<ResourceId, IReadOnlyList<ResourceId>>? outputs = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var entries = manifest.Definitions;
        var indices = new Dictionary<ResourceId, int>(entries.Count);
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index]?.Resource is not Resource resource)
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
            var dependenciesOfEntry = entry.Resource.DependsOn.Concat(outputs?.GetValueOrDefault(entry.Resource.Id) ?? []).Distinct().ToArray();
            if (dependenciesOfEntry.Length == 0)
            {
                continue;
            }

            var prerequisiteIndices = new List<int>(dependenciesOfEntry.Length);
            foreach (var prerequisite in dependenciesOfEntry)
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

        var order = new List<ResourceDefinition>(entries.Count);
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
                    order.Add(entries[resourceIndex]);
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

        return new ResourceManagerManifest(order);
    }

    private enum VisitState
    {
        Unvisited,
        Visiting,
        Applied,
    }
}
