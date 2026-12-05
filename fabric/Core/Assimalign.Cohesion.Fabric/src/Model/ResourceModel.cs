using System;
using System.Collections.Generic;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The typed desired resources and their apply prerequisites for one application.
/// </summary>
public sealed class ResourceModel : IResourceModel
{
    public ResourceModel(TenantInfo tenant, ApplicationInfo application, IReadOnlyList<ResourceModelEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(entries);
        Tenant = tenant;
        Application = application;
        Entries = Array.AsReadOnly<ResourceModelEntry>([.. entries]);
    }

    public TenantInfo Tenant { get; }
    public ApplicationInfo Application { get; }
    public IReadOnlyList<ResourceModelEntry> Entries { get; }

    IReadOnlyList<IResourceModelEntry> IResourceModel.Entries => Entries;

    /// <summary>
    /// Gets the entries ordered with each resource's prerequisites before the resource.
    /// </summary>
    /// <returns>The model entries in apply order.</returns>
    /// <exception cref="ArgumentException">
    /// A resource is missing or duplicated, a prerequisite is missing, or the graph contains a cycle.
    /// </exception>
    public IReadOnlyList<ResourceModelEntry> GetApplyOrder()
    {
        var entries = Entries;
        var indices = new Dictionary<ResourceId, int>(entries.Count);
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index]?.Resource is not IResource resource)
            {
                throw new ArgumentException(ErrorMessages.ManifestResourceMissing);
            }
            if (!indices.TryAdd(resource.Id, index))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ManifestResourceDuplicate,
                    resource.Id));
            }
        }

        var prerequisites = new List<int>?[entries.Count];
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.DependsOn.Count == 0)
            {
                continue;
            }

            var prerequisiteIndices = new List<int>(entry.DependsOn.Count);
            foreach (var prerequisite in entry.DependsOn)
            {
                if (!indices.TryGetValue(prerequisite, out var prerequisiteIndex))
                {
                    throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ManifestDependencyEndpointMissing,
                        entry.Resource.Id, prerequisite));
                }
                prerequisiteIndices.Add(prerequisiteIndex);
            }
            prerequisiteIndices.Sort();
            prerequisites[index] = prerequisiteIndices;
        }

        var order = new List<ResourceModelEntry>(entries.Count);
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
                        entries[resourceIndex].Resource.Id));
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

        return order.AsReadOnly();
    }

    private enum VisitState
    {
        Unvisited,
        Visiting,
        Applied,
    }
}
