using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a typed reference to a portable resource output.
/// </summary>
/// <typeparam name="T">The type of value carried by the declaration.</typeparam>
public sealed class Output<T> where T : notnull
{
    internal Output(FabricRef reference, ResourceIdentity source)
    {
        Ref = reference;
        Source = source;
    }

    /// <summary>
    /// Gets the structural reference to the output.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FabricRef Ref { get; }

    /// <summary>
    /// Gets the identity of the resource that produces the output.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity Source { get; }

    /// <inheritdoc />
public override string ToString()
        => Declared.Mark($"the output '{Ref.Path?.Split('/')[^1]}' of '{Source.Name}'");
}
