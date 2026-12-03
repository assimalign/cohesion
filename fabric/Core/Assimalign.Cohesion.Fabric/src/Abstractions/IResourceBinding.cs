namespace Assimalign.Cohesion.Fabric;

/// <summary>Contributes a typed prerequisite for an existing declaration.</summary>
public interface IResourceBinding
{
    /// <summary>Builds or selects the resource that must be applied first.</summary>
    /// <param name="resource">The resource to which the binding is attached.</param>
    /// <returns>The typed prerequisite.</returns>
    IResource Bind(IResource resource);
}
