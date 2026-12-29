using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The scan of a table that a subquery reads once per outer row. From the second run on the statement
/// keeps the rows by the value the condition compares with the outer row, so a run looks its rows up.
/// </summary>
/// <remarks>
/// It is a scan to everything that ranks paths. A run gives the rows in the order of the scan and may
/// give more than the condition admits: the condition is still checked for every one.
/// </remarks>
[DebuggerDisplay("SqlKeyedRowsPath")]
[DebuggerTypeProxy(typeof(SqlKeyedRowsPath.DebugView))]
internal record SqlKeyedRowsPath : SqlScanPath
{
    internal SqlKeyedRowsPath(SqlRowKey[] keys, SqlBoundExpression[] filters, bool isWholeCondition, int offset)
    {
        Keys = keys;
        Filters = filters;
        IsWholeCondition = isWholeCondition;
        Offset = offset;
    }

    internal SqlRowKey[] Keys { get; }

    // Terms that read this table alone. A row that fails one is not kept.
    internal SqlBoundExpression[] Filters { get; }

    // Whether no term of the condition can fail or have an effect. Without that a term that is NULL
    // does not end the check of a row, because a later term may still fail.
    internal bool IsWholeCondition { get; }

    // Where the columns of the table begin in the rows that the keys and filters read.
    internal int Offset { get; }

    // Keep the ordinary scan path at its original size. Only an indexed source
    // needs the additional reference, including when it supplies a hash build.
    internal SqlKeyedRowsPath WithSource(SqlAccessPath source) => source switch
    {
        SqlIndexSeekPath seek => new SqlKeyedIndexPath(this, seek),
        SqlScanPath scan when this is SqlKeyedIndexPath => new SqlKeyedRowsPath(Keys, Filters, IsWholeCondition, Offset) { Cost = scan.Cost },
        _ => this,
    };

    private sealed class DebugView
    {
        private readonly SqlKeyedRowsPath _target;

        public DebugView(SqlKeyedRowsPath value)
        {
            _target = value;
        }

        public SqlRowKey[] Keys => _target.Keys;
        public SqlBoundExpression[] Filters => _target.Filters;
        public bool IsWholeCondition => _target.IsWholeCondition;
        public int Offset => _target.Offset;
    }
}

/// <summary>
/// The first run and the shared read both visit the constant ranges.
/// </summary>
internal sealed record SqlKeyedIndexPath : SqlKeyedRowsPath
{
    internal SqlKeyedIndexPath(SqlKeyedRowsPath path, SqlIndexSeekPath seek) : base(path)
    {
        Seek = seek;
        Cost = seek.Cost;
    }

    internal SqlIndexSeekPath Seek { get; }
}
