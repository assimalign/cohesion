using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Mandatory equality keys. Ordinals address the stored values in the input frames.
/// </summary>
internal record SqlHashJoinPath(int[] OuterOrdinals, int[] InnerOrdinals, Collation[] Collations,
    SqlBoundExpression[]? OuterExpressions = null, SqlBoundExpression[]? InnerExpressions = null)
{
    internal bool Computed => this is SqlComputedHashJoinPath;

    // A computed input owns a full frame. The opposite side's slots are empty
    // until the join copies that side in. Excess expressions use a private suffix,
    // addressed from the end so lock marks and DML identities keep their offsets.
    internal static int Slot(int ordinal, int width) => ordinal < 0 ? width + ordinal : ordinal;

    internal static object?[] Materialize(object?[] row, int[] ordinals, SqlBoundExpression[] expressions,
        SqlExpressionEvaluator evaluator, bool borrowed = false)
    {
        int extra = 0;
        foreach (int ordinal in ordinals) { extra = Math.Max(extra, -ordinal); }
        if (extra != 0) { Array.Resize(ref row, row.Length + extra); }
        else if (borrowed) { row = (object?[])row.Clone(); }
        for (int i = 0; i < expressions.Length; i++)
        {
            int at = Slot(ordinals[i], row.Length);
            if (expressions[i] is not SqlBoundColumn) { row[at] = evaluator.Evaluate(expressions[i], row); }
            if (row[at] is null) { break; }
        }
        return row;
    }

    internal static int ClearKeys(object?[] row, int[] ordinals, SqlBoundExpression[] expressions)
    {
        int extra = 0;
        for (int i = 0; i < expressions.Length; i++)
        {
            if (expressions[i] is SqlBoundColumn) { continue; }
            // A private suffix already lives on a separate copy. The
            // caller may be restoring the original frame after an error.
            if (ordinals[i] < 0) { extra = Math.Max(extra, -ordinals[i]); }
            else { row[ordinals[i]] = null; }
        }
        return extra;
    }

    internal object?[] UnmatchedRow(object?[] row)
    {
        int extra = InnerExpressions is null ? 0 : ClearKeys(row, InnerOrdinals, InnerExpressions);
        return extra == 0 ? row : row[..^extra];
    }

    internal bool TryHash(object?[] row, int[] ordinals, out int result)
    {
        var hash = new HashCode();
        for (int i = 0; i < ordinals.Length; i++)
        {
            if (row[Slot(ordinals[i], row.Length)] is not { } value) { result = 0; return false; }
            hash.Add(SqlValueComparer.GetHashCode(value, Collations[i]));
        }
        result = hash.ToHashCode();
        return true;
    }

    // Hash equality is only a candidate. Compare the saved values, including
    // collisions, before the caller runs any remaining ON terms.
    internal bool EqualKeys(object?[] outer, object?[] inner)
    {
        for (int i = 0; i < Collations.Length; i++)
        {
            object left = outer[Slot(OuterOrdinals[i], outer.Length)]!;
            object right = inner[Slot(InnerOrdinals[i], inner.Length)]!;
            if (SqlValueComparer.Compare(left, right, Collations[i]) != 0) { return false; }
        }
        return true;
    }
}

// Keep the residual only on computed paths. Ordinary joins retain their existing
// plan size and recheck the complete ON against each hash candidate.
internal sealed record SqlComputedHashJoinPath(int[] OuterOrdinals, int[] InnerOrdinals, Collation[] Collations,
    SqlBoundExpression[]? OuterExpressions, SqlBoundExpression[]? InnerExpressions, SqlBoundExpression? Residual)
    : SqlHashJoinPath(OuterOrdinals, InnerOrdinals, Collations, OuterExpressions, InnerExpressions);
