using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>The bindings attached to a resource declaration, in declaration order.</summary>
public interface IResourceBindingCollection : IEnumerable<IResourceBinding>
{
    /// <summary>Attaches a binding to expand when the application builds.</summary>
    /// <param name="binding">The binding to attach.</param>
    void Add(IResourceBinding binding);
}
