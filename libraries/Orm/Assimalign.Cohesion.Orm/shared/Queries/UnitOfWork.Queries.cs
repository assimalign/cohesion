using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class UnitOfWork
{
    /// <summary>
    /// Sends a query and creates its results.
    /// </summary>
    /// <typeparam name="T">The type of a result.</typeparam>
    /// <param name="map">The entity class.</param>
    /// <param name="steps">The calls on the query.</param>
    /// <param name="cancellationToken">The token to stop with.</param>
    /// <returns>The results in their order.</returns>
    public ValueTask<List<T>> QueryAsync<T>(EntityMap map, IReadOnlyList<QueryStep> steps, CancellationToken cancellationToken)
        => RunAsync(() => ReadAsync<T>(map, steps, cancellationToken));

    private partial ValueTask<List<T>> ReadAsync<T>(EntityMap map, IReadOnlyList<QueryStep> steps, CancellationToken cancellationToken);
}
