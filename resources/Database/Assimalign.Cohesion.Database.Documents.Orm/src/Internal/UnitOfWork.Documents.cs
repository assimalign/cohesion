using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Documents.Orm.Internal;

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
        if (plan.Statements.Count == 0)
        {
            return;
        }

        bool isTransaction = plan.Statements is not [{ IsWhole: true }];
        DocumentSaveStatement? current = null;
        bool isLast = false;
        try
        {
            // An open transaction ends without its changes when the connection goes back to the client.
            DocumentConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                if (isTransaction)
                {
                    await connection.ExecuteAsync("BEGIN", cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                foreach (DocumentSaveStatement statement in plan.Statements)
                {
                    (current, isLast) = (statement, !isTransaction);
                    if (await connection.ExecuteAsync(statement.Text, statement.Parameters.CreateParameters(), cancellationToken).ConfigureAwait(false) < statement.ExpectedCount)
                    {
                        // The statement changed nothing that stays, so nothing is open when the next one fails.
                        isLast = false;
                        throw SaveException.CreateMissing(statement, isOutdated: statement.FindText is { } text && await connection.QueryAsync(text,
                            statement.Parameters.CreateParameters(), cancellationToken).ConfigureAwait(false) is { Documents.Count: var count } && count == statement.ExpectedCount);
                    }
                }

                if (isTransaction)
                {
                    (current, isLast) = (null, true);
                    await connection.ExecuteAsync("COMMIT", cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (DocumentClientException error)
        {
            throw SaveException.Create(error, current, isLast);
        }
    }
}
