using System.Collections.Generic;
using System.Linq;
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

    /// <summary>
    /// Sends a query that returns only the number of its results.
    /// </summary>
    /// <param name="map">The entity class.</param>
    /// <param name="steps">The calls on the query.</param>
    /// <param name="cancellationToken">The token to stop with.</param>
    /// <returns>The number of results.</returns>
    public async ValueTask<long> CountAsync(EntityMap map, IReadOnlyList<QueryStep> steps, CancellationToken cancellationToken)
    {
        // Conditions and pages change the number. A condition can also need the results of a Select before it, and the order
        // that says which results the page before it has.
        List<QueryStep> needed = [new QueryStep.CountResults()];
        bool hasCondition = false;
        bool hasPage = false;
        foreach (QueryStep step in steps.Reverse())
        {
            hasCondition |= step is QueryStep.Where;
            hasPage |= hasCondition && step is QueryStep.Skip or QueryStep.Take;
            if (step switch { QueryStep.Select => hasCondition, QueryStep.OrderBy => hasPage, QueryStep.Include => false, _ => true })
            {
                needed.Insert(0, step);
            }
        }

        return (await QueryAsync<long>(map, needed, cancellationToken).ConfigureAwait(false))[0];
    }

    private partial ValueTask<List<T>> ReadAsync<T>(EntityMap map, IReadOnlyList<QueryStep> steps, CancellationToken cancellationToken);
}
