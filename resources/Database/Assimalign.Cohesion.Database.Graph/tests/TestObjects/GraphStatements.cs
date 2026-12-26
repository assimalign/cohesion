using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

internal static class GraphStatements
{
    /// <summary>
    /// A property value that fits an element once and passes its 16 MiB limit twice.
    /// </summary>
    internal static readonly string HalfElement = new('h', 8 * 1024 * 1024);

    internal static ValueTask<GraphDatabaseEngine> DeclaredAsync(params string[] statements)
        => GraphDatabaseEngine.CreateBuilder("declarations")
            .AddDatabase("graph", database => database.Script((_, _) => ValueTask.FromResult<IReadOnlyList<string>>(statements)))
            .BuildAsync(TestTimeout.Token());

    internal static async ValueTask EditCatalogAsync(
        GraphDatabaseSession session,
        Func<GraphCatalog, TransactionContext, ValueTask> change,
        CancellationToken token = default)
    {
        var database = session.Database;
        await database.RunAsync(session, async operation =>
        {
            await database.LockWriterAsync(operation, token);
            await change(database.Catalog, operation.Context);
            return true;
        }, token);
    }

    internal static async ValueTask RunAsync(GraphDatabaseSession session, string command, CancellationToken token = default)
    {
        await session.ExecuteAsync(command, cancellationToken: token);
    }

    internal static async Task<List<object?[]>> RowsAsync(GraphDatabaseSession session, string command, CancellationToken token = default)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(command, cancellationToken: token);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(token))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows;
    }

    internal static async Task<GqlGraphTypeCommand?> CurrentAsync(GraphDatabaseSession session, CancellationToken token = default)
    {
        var row = (await RowsAsync(session, "SHOW CURRENT GRAPH TYPE", token)).SingleOrDefault();
        if (row is null) { return null; }
        var statement = (GqlQueryStatement)new GqlQueryParser().Parse((string)row[2]!);
        return statement.GqlExpression.SchemaCommand!.GraphType!;
    }
}
