using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Registers the declared properties types accepted by Resource Manager patches.
/// </summary>
public sealed class ResourcePatchOptions
{
    private readonly ConcurrentDictionary<ResourceCategory, ResourcePatchContract> _contracts = new();

    /// <summary>
    /// Registers a properties type for a resource category and optionally configures structured value codecs.
    /// </summary>
    public ResourcePatchOptions Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties>(
        ResourceCategory category, Action<ResourcePatchContract<TProperties>>? configure = null)
        where TProperties : ResourceProperties
    {
        ArgumentNullException.ThrowIfNull(category);
        var contract = new ResourcePatchContract<TProperties>();
        configure?.Invoke(contract);
        contract.Seal();
        if (!_contracts.TryAdd(category, contract))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourcePatchDuplicateCategory, category));
        }
        return this;
    }

    /// <summary>
    /// Finds the declared patch contract for a resource category.
    /// </summary>
    public bool TryGetContract(ResourceCategory category, [NotNullWhen(true)] out ResourcePatchContract? contract)
        => _contracts.TryGetValue(category, out contract);
}
