using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

/// <summary>
/// Creates constraints without the statement planner's work and memory accounting.
/// </summary>
internal static class GraphCatalogExtensions
{
    extension(GraphCatalog catalog)
    {
        internal ValueTask CreateConstraintAsync(GraphConstraintMetadata constraint, TransactionContext context,
            CancellationToken cancellationToken = default)
            => catalog.CreateConstraintAsync(constraint, context, cancellationToken, null, null);
    }
}
