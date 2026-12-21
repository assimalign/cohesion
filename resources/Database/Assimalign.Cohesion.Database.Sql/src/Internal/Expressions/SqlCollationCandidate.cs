using System;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// One expression's collation and how strongly it binds: 3 for an explicit <c>COLLATE</c>, 2 for a
/// column declared with a collation or a subquery's value, 1 for a column that inherits the database
/// default, 0 when the expression has none. A deferred candidate carries the term that decides it
/// when the comparison runs (<see cref="SqlBoundCollation"/>).
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlCollationCandidate")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlCollationCandidate.DebugView))]
internal readonly struct SqlCollationCandidate
{
    // Keep the candidate at two references and a word, including in argument arrays.
    // The source is the existing span or COLLATE node for fixed inputs, or the
    // term that supplies a deferred input. Only conflicts need a second id.
    private readonly Collation? _collation;
    private readonly object? _source;
    private readonly byte? _conflict;

    internal SqlCollationCandidate(Collation? collation, int priority, Location? location = null)
    {
        _collation = collation;
        Priority = priority;
        _source = location;
    }

    internal SqlCollationCandidate(Collation collation, SqlCollateExpression clause)
    {
        _collation = collation;
        Priority = 3;
        _source = clause;
    }

    private SqlCollationCandidate(SqlCollationTerm term) => _source = term;

    private SqlCollationCandidate(SqlCollationCandidate first, SqlCollationCandidate second)
    {
        _collation = first._collation;
        Priority = first.Priority;
        _conflict = second.Collation!.Id;
        _source = second._source;
    }

    // An indeterminate value has no declared collation at a relation boundary.
    internal Collation? Collation => IsIndeterminate ? null : _collation;
    internal int Priority { get; }
    internal bool IsIndeterminate => _conflict.HasValue;
    // A bare IN predicate compares as BOOLEAN. Its deferred contribution is
    // relevant when embedded in a text value (for example, concatenation).
    internal SqlCollationCandidate Comparand => _source is SqlCollationSubqueryTerm ? default : this;

    internal bool IsDeferred => _source is SqlCollationTerm;
    internal static SqlCollationCandidate Deferred(SqlCollationTerm term) => new(term);

    internal SqlCollationCandidate Resolve(SqlSubqueryValues? subqueries)
        => _source is SqlCollationTerm term ? term.Resolve(subqueries) : this;

    /// <summary>
    /// Merges two fixed inputs. A stronger candidate clears an implicit conflict.
    /// A peer cannot clear it, even if it matches one of the original inputs.
    /// Recursive UNION inspects this state directly for its anchor diagnostic.
    /// </summary>
    internal static SqlCollationCandidate Combine(SqlCollationCandidate first, SqlCollationCandidate second)
    {
        if (first.Priority != second.Priority) { return first.Priority > second.Priority ? first : second; }
        if (first.IsIndeterminate || first.Priority == 0) { return first; }
        if (second.IsIndeterminate) { return second; }
        return first.Collation == second.Collation ? first : new(first, second);
    }

    /// <summary>
    /// Explicit peers must agree even in a projection (PostgreSQL parse_collate.c).
    /// An implicit mismatch waits for an operation that requires a collation.
    /// </summary>
    internal static SqlCollationCandidate Choose(SqlCollationCandidate first, SqlCollationCandidate second)
    {
        var result = Combine(first, second);
        if (result.Priority == 3) { result.Require(); }
        return result;
    }

    internal Collation? Require()
    {
        if (_conflict is byte id)
        {
            var location = _source is SqlCollateExpression clause ? OperandLocation(clause) : _source as Location;
            throw SqlPlanningException.CollationMismatch(Priority == 3, _collation!, Collation.FromId(id), location);
        }
        return Collation;
    }

    // The parser locates COLLATE at its suffix. Form the full operand
    // span only when issuing a diagnostic.
    internal static Location? OperandLocation(SqlExpression expression)
        => expression is SqlCollateExpression { Location: { } suffix, Operand.Location: { } start }
            ? Location.Create(start.StartLine, suffix.EndLine, start.Start, suffix.End) : expression.Location;

    /// <summary>
    /// Folds the candidates of an expression's operands, in operand order, into the expression's own
    /// candidate, retaining the first conflict at the strongest priority.
    /// </summary>
    /// <param name="candidates">The operands' candidates, in order.</param>
    /// <returns>The expression's candidate; fixed when every operand's is.</returns>
    internal static SqlCollationCandidate Fold(ReadOnlySpan<SqlCollationCandidate> candidates)
    {
        SqlCollationCandidate best = default;
        for (int index = 0; index < candidates.Length; index++)
        {
            var candidate = candidates[index];
            if (candidate.IsDeferred)
            {
                // The rest of the fold waits for run time; the best fixed candidate so far leads it.
                var terms = new SqlCollationCandidate[candidates.Length - index + 1];
                terms[0] = best;
                candidates[index..].CopyTo(terms.AsSpan(1));
                return Deferred(new SqlCollationFoldTerm(terms));
            }

            best = Choose(best, candidate);
        }

        return best;
    }

    /// <summary>The fold of two operands' candidates (see <see cref="Fold(ReadOnlySpan{SqlCollationCandidate})"/>).</summary>
    /// <param name="first">The first operand's candidate.</param>
    /// <param name="second">The second operand's candidate.</param>
    /// <returns>The expression's candidate.</returns>
    internal static SqlCollationCandidate Fold(SqlCollationCandidate first, SqlCollationCandidate second)
        => !first.IsDeferred && !second.IsDeferred
            ? Choose(first, second)
            : Fold([first, second]);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlCollationCandidate value)
        {
            _ = value;
        }
    }
}
