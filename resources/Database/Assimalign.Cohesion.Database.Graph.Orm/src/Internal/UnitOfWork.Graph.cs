using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Graph.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class UnitOfWork
{
    public required GraphClient Client { get; init; }

    private async partial ValueTask<List<T>> ReadAsync<T>(EntityMap map, IReadOnlyList<QueryStep> steps, CancellationToken cancellationToken)
    {
        QueryPlan plan = new(map, steps);
        GraphResultSet rows;
        GraphConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            rows = await connection.QueryAsync(plan.Text, plan.Statement.CreateParameters(), cancellationToken).ConfigureAwait(false);
        }

        lock (Lock)
        {
            return plan.Read<T>(rows, this);
        }
    }

    private async partial ValueTask WriteAsync(SavePlan plan, CancellationToken cancellationToken)
    {
        if (plan.Statements.Count == 0)
        {
            return;
        }

        bool isTransaction = plan.Statements.Count > 1;
        GraphSaveStatement? current = null;
        bool isLast = false;
        try
        {
            // An open transaction ends without its changes when the connection goes back to the client.
            GraphConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                if (isTransaction)
                {
                    await connection.ExecuteAsync("BEGIN", cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                foreach (GraphSaveStatement statement in plan.Statements)
                {
                    (current, isLast) = (statement, !isTransaction);
                    await connection.ExecuteAsync(statement.Text, statement.Parameters.CreateParameters(), cancellationToken).ConfigureAwait(false);
                }

                if (isTransaction)
                {
                    (current, isLast) = (null, true);
                    await connection.ExecuteAsync("COMMIT", cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (GraphClientException error)
        {
            throw SaveException.Create(error, current, isLast);
        }
    }
}
