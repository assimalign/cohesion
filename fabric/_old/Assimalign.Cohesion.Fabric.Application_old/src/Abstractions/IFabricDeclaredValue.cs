using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Gives providers the structural value recorded in a declaration.</summary>
/// <typeparam name="T">The type of the literal value.</typeparam>
public interface IFabricDeclaredValue<T> where T : notnull
{
    /// <summary>Gets the literal or structural reference.</summary>
    FabricValue<T> Value { get; }

    /// <summary>Gets the resource that produces the referenced output, when applicable.</summary>
    ResourceIdentity? Source { get; }

    /// <summary>Formats the reference target or the literal.</summary>
    /// <returns>The formatted value.</returns>
    string Describe();
}
