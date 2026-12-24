using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class UnitOfWork
{
    public required SqlClient Client { get; init; }

    private async partial ValueTask<List<T>> ReadAsync<T>(EntityMap map, IReadOnlyList<QueryStep> steps, CancellationToken cancellationToken)
    {
        SqlQueryPlan plan = new(map, steps);
        SqlResultSet rows;
        SqlConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            rows = await connection.QueryAsync(plan.Statement.CreateCommand(plan.Text), cancellationToken).ConfigureAwait(false);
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

        // The database stores a single statement as a whole without a transaction.
        bool isTransaction = plan.Statements.Count > 1;
        SqlSaveStatement? current = null;
        bool isLast = false;
        try
        {
            // An open transaction ends without its changes when the connection goes back to the client.
            SqlConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                if (isTransaction)
                {
                    await connection.ExecuteAsync("BEGIN", cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                foreach (SqlSaveStatement statement in plan.Statements)
                {
                    (current, isLast) = (statement, !isTransaction);
                    if (await connection.ExecuteAsync(statement.CreateCommand(), cancellationToken).ConfigureAwait(false) < statement.ExpectedCount)
                    {
                        throw SaveException.CreateNotFound(statement);
                    }
                }

                if (isTransaction)
                {
                    (current, isLast) = (null, true);
                    await connection.ExecuteAsync("COMMIT", cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (SqlClientException error)
        {
            throw SaveException.Create(error, current, isLast);
        }
    }
}
