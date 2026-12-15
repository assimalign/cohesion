using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private bool _inferringCopyOutput;

    private SqlPlan PlanCopyQuery(SqlQueryBodyExpression query, out SqlProjection[] casts)
    {
        // Keep the bound SELECT's output type and domain, including expression-only
        // cast targets such as REGCLASS. Do not rebind them as table declarations.
        _inferringCopyOutput = true;
        try
        {
            var plan = PlanOnce(query);
            casts = BindCopyQueryCasts(plan);
            return plan;
        }
        finally { _inferringCopyOutput = false; }
    }

    private SqlProjection[] BindCopyQueryCasts(SqlPlan plan)
    {
        var input = plan is SqlSequenceScopePlan sequence ? sequence.Input : plan;
        var (output, source, _) = QueryOutput(input);
        // Duplicate display names are legal in a query. Bind text conversion by ordinal
        // using private column names, and keep the original labels for HEADER and FORCE_QUOTE.
        var ordinals = Enumerable.Range(0, output.Count)
            .Select(i => "c" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
        var columns = new SqlCatalogColumn[output.Count];
        for (int i = 0; i < columns.Length; i++)
        {
            var projection = output[i];
            var (type, domain, _) = SetColumn(projection, source);
            var candidate = projection.Metadata?.Collation ?? default;
            columns[i] = new SqlCatalogColumn(ordinals[i], type, projection.IsNullable,
                collation: (type.ElementType ?? type).Type is DatabaseType.String or DatabaseType.Character && candidate.Priority >= 2
                    ? candidate.Collation : null, domainName: domain);
        }
        return SqlQueryExecutor.BindCopyCasts(columns, ordinals, output.Select(p => p.Name).ToArray(),
            _catalog.DefaultCollation, _functions, _cancellationToken);
    }
}
