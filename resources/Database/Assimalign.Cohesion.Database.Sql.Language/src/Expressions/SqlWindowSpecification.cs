using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>The partition, ordering and optional frame of a window, optionally copied from an earlier definition.</summary>
[System.Diagnostics.DebuggerDisplay("SqlWindowSpecification")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlWindowSpecification
{
    private readonly SqlSyntaxList<SqlExpression> _partitionBy;
    private readonly SqlSyntaxList<SqlOrderByColumn> _orderBy;

    internal SqlWindowSpecification(string? existingWindow, SqlSyntaxList<SqlExpression> partitionBy, SqlSyntaxList<SqlOrderByColumn> orderBy, SqlWindowFrame? frame = null)
    {
        ExistingWindow = existingWindow;
        _partitionBy = partitionBy;
        _orderBy = orderBy;
        Frame = frame;
    }
    /// <summary>Gets the earlier window being copied.</summary>
    public string? ExistingWindow { get; }
    /// <summary>Gets the partition keys.</summary>
    public IReadOnlyList<SqlExpression> PartitionBy => _partitionBy;
    /// <summary>Gets the ordering keys.</summary>
    public IReadOnlyList<SqlOrderByColumn> OrderBy => _orderBy;
    /// <summary>Gets the explicit frame, or null for the peer-based SQL default.</summary>
    public SqlWindowFrame? Frame { get; }
    internal int ExpressionDepth
    {
        get
        {
            int depth = SqlExpression.DepthOf(_partitionBy);
            foreach (var key in _orderBy) { depth = Math.Max(depth, key.Expression.Depth); }
            return Math.Max(depth, Math.Max(Frame?.Start.Offset?.Depth ?? 0, Frame?.End.Offset?.Depth ?? 0));
        }
    }
    private sealed class DebugView
    {
        private readonly SqlWindowSpecification _value;
        public DebugView(SqlWindowSpecification value) { _value = value; }
        public SqlWindowFrame? Frame => _value.Frame;
        public string? ExistingWindow => _value.ExistingWindow;
        public IReadOnlyList<SqlExpression> PartitionBy => _value.PartitionBy;
        public IReadOnlyList<SqlOrderByColumn> OrderBy => _value.OrderBy;
    }
}
