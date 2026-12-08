namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A binding whose contributed resource has a known type.
/// </summary>
/// <typeparam name="TReference">The type of the contributed resource.</typeparam>
public abstract class ResourceBinding<TReference> : ResourceBinding where TReference : IResource
{
    /// <summary>
    /// Creates a binding that contributes the given resource.
    /// </summary>
    /// <param name="reference">The resource the binding contributes.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="reference"/> is <see langword="null"/>.</exception>
    protected ResourceBinding(TReference reference) : base(reference)
    {
    }

    /// <summary>
    /// Gets the resource contributed by the binding, as its own type.
    /// </summary>
    public new virtual TReference Reference => (TReference)base.Reference;
}
