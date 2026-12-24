using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Client;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class UnitOfWork
{
    public required DocumentClient Client { get; init; }

    private async partial ValueTask<List<T>> ReadAsync<T>(EntityMap map, IReadOnlyList<QueryStep> steps, CancellationToken cancellationToken)
    {
        QueryPlan plan = new(map, steps);
        DocumentResultSet rows;
        DocumentConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            rows = await connection.QueryAsync(plan.Text, plan.Statement.CreateParameters(), cancellationToken).ConfigureAwait(false);
        }

        lock (Lock)
        {
            return plan.Read<T>(rows.Documents, this);
        }
    }

    private async partial ValueTask WriteAsync(SavePlan plan, CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw new System.NotSupportedException();
    }
}
