using System;
using System.Collections;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A complete operand at a FULL boundary, retaining its original column interval.
/// </summary>
internal sealed record SqlJoinOperand(string Name, SqlPlan Query, IReadOnlyList<SqlCatalogColumn> Columns)
    : SqlDerivedRelation(Name, Query, Columns)
{
    internal bool StoredInputs { get; init; }
}

/// <summary>
/// The outputs of a joined operand: an interval of its own frame, slot by slot. A row of the
/// operand is a copy of that interval, so no column is projected on its own.
/// </summary>
internal sealed class SqlFrameInterval : IReadOnlyList<SqlProjection>
{
    private readonly SqlProjection[] _projections;
    private readonly int _start;

    internal SqlFrameInterval(SqlProjection[] projections, int start)
    {
        _projections = projections;
        _start = start;
    }

    public SqlProjection this[int index] => _projections[index];

    public int Count => _projections.Length;

    public IEnumerator<SqlProjection> GetEnumerator() => ((IEnumerable<SqlProjection>)_projections).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _projections.GetEnumerator();

    /// <summary>
    /// Copies the interval. Only a mutable binary value that another row shares is copied itself.
    /// </summary>
    internal object?[] Copy(object?[] row, SqlExpressionEvaluator evaluator)
    {
        var output = new object?[_projections.Length];
        Array.Copy(row, _start, output, 0, output.Length);
        for (int i = 0; i < output.Length; i++)
        {
            if (output[i] is byte[]) { output[i] = evaluator.DeliverColumn(row, _start + i); }
        }
        return output;
    }
}

/// <summary>
/// One null extension over a contiguous range of steps. The search can move the prefix,
/// so execution uses distances from the step that opens or closes the block.
/// </summary>
internal sealed record SqlJoinBlock(int Start, int End, SqlBoundExpression On, SqlJoinBlock? Parent)
{
    public int Width => End - Start + 1;
    public SqlBoundExpression? Guard { get; set; }
    public SqlBoundExpression? Check { get; set; }
    public SqlBoundExpression? After { get; set; }
}

/// <summary>
/// The search prices these inputs in fixed order. Their conditions hold inside the
/// block only. An interior step with no opening block requires an actual partner.
/// </summary>
internal sealed record SqlBlockStep(int Binding, SqlBoundExpression? Condition, SqlJoinIndexPath? Access,
    SqlJoinBlock Owner, SqlJoinBlock? Opens, List<SqlJoinBlock>? Closes)
    : SqlJoinStep(Binding, SqlJoinType.LeftOuter, Condition, Access);
