using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The derived relation supplies the caller's column namespace and correlation.
// SQL bodies keep a real child plan, with one positional parameter frame per call.
[DebuggerDisplay("{Name,nq} ({Columns.Length} columns)")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed record SqlRowScanPlan : SqlPlan
{
    internal SqlRowScanPlan(string? name, SqlCatalogColumn[] columns, SqlBoundExpression[][] rows,
        IReadOnlyList<SqlSubqueryBinding> queries, bool ordinality)
    {
        Name = name;
        Columns = columns;
        Rows = rows;
        Queries = queries;
        Ordinality = ordinality;
        ExactRows = name is null ? rows.Length : null;
    }

    internal string? Name { get; }
    internal SqlCatalogColumn[] Columns { get; }
    internal SqlBoundExpression[][] Rows { get; }
    internal IReadOnlyList<SqlSubqueryBinding> Queries { get; init; }
    internal bool Ordinality { get; }
    internal bool StreamsRows => Builtin is not null || JsonTable is not null;
    internal SqlJsonTableScan? JsonTable { get; init; }
    internal SqlTableFunction? Builtin { get; init; }
    internal SqlSubqueryBinding? Body { get; init; }
    internal SqlBoundCast[]? Conversions { get; init; }
    internal bool Strict { get; init; }

    /// <summary>
    /// Gets the number of rows where it is known before the scan: a VALUES list, or a function that counts them from fixed arguments.
    /// </summary>
    internal long? ExactRows { get; init; }

    internal long Estimate => ExactRows ?? 1000;

    private sealed class DebugView
    {
        public DebugView(SqlRowScanPlan value) { _ = value; }
    }
}
