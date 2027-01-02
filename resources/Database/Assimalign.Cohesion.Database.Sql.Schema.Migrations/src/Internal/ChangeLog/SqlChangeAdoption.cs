using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

internal static class SqlChangeAdoption
{
    internal static async ValueTask<int> FindAsync(SqlDatabaseSession live, SqlChangeLog log,
        IReadOnlyList<SqlScriptReceipt> receipts, Collation? collation, CancellationToken token = default)
    {
        var database = await SqlMigrationCatalog.ReadAsync(live, token: token).ConfigureAwait(false);
        var completed = receipts.Where(r => r.IsComplete &&
            !r.Name.StartsWith(SqlSchemaTransition.Prefix, StringComparison.Ordinal) &&
            !r.Name.StartsWith(SqlChangeLogHistory.Prefix, StringComparison.Ordinal))
            .Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        int minimum = Minimum(log, completed);

        var builder = SqlChangeLogRehearsal.Builder(live.Database);
        builder.AddDatabase(live.Database.Name, db => db.DefaultCollation = collation);
        await using var engine = await builder.BuildAsync(token).ConfigureAwait(false);
        var empty = await engine.OpenDatabaseAsync(live.Database.Name, token).ConfigureAwait(false);
        await using var session = await empty.CreateSessionAsync(token).ConfigureAwait(false);

        // An unrelated object and all its members add the same cost at every point.
        // Rank against the entire database as we go. Once we know the union of
        // log names, discard unrelated objects for the final comparison. This
        // retains only the closest snapshot, even for long logs with drops.
        var scope = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = database.Objects.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        SqlMigrationCatalog? best = null;
        (int Distance, int NegativeMatches) score = (int.MaxValue, 0);
        int point = 0;
        for (int index = 0; index <= log.ChangeSets.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (index > 0)
            {
                var change = log.ChangeSets[index - 1];
                var statements = new List<Range>();
                SqlScriptSplitter.Split(change.Sql, statements.Add);
                foreach (var range in statements)
                {
                    var result = await session.ExecuteAsync(change.Sql[range], cancellationToken: token).ConfigureAwait(false);
                    if (result is DatabaseResultSet rows) { await rows.DisposeAsync().ConfigureAwait(false); }
                }
            }
            var state = await SqlMigrationCatalog.ReadAsync(session, token: token).ConfigureAwait(false);
            scope.UnionWith(state.Objects.Keys);
            if (index < minimum) { continue; }
            var comparison = SqlCatalogComparison.Compare(state, database, all, token);
            var candidate = (comparison.Distance, -comparison.CommonObjects);
            if (candidate.CompareTo(score) >= 0) { continue; }
            (point, best, score) = (index, state, candidate);
        }

        var final = SqlCatalogComparison.Compare(best!, database, scope, token);
        if (final.Differences == 0) { return point; }
        throw point == 0
            ? SqlSchemaTransition.Failure("CS03204", ErrorMessages.AdoptionFailedAtStart, final.Message)
            : SqlSchemaTransition.Failure("CS03204", ErrorMessages.AdoptionFailed, log.ChangeSets[point - 1].Id, final.Message);
    }

    internal static int Minimum(SqlChangeLog log, IReadOnlySet<string> completed)
    {
        for (int i = log.ChangeSets.Count; i > 0; i--)
        {
            if (completed.Contains(log.ChangeSets[i - 1].Id)) { return i; }
        }
        return 0;
    }
}
