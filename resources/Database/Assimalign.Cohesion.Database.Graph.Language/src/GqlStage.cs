using System.Collections.Generic;
using System.Threading;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>A source-ordered operation on a graph binding table.</summary>
// Deviates from the repo interface-first rule per design decision: Database AST variants are concrete-first with an abstract stage base and sealed leaves (owner, 2026-10-04; database-area.md).
public abstract record GqlStage
{
    /// <summary>Initializes a stage in this assembly's variant family.</summary>
    /// <param name="location">The source span.</param>
    private protected GqlStage(Location? location = null) => Location = location;

    /// <summary>Gets the source span.</summary>
    public Location? Location { get; init; }

    /// <summary>
    /// Determines whether this stage or one of its nested query stages modifies the graph.
    /// </summary>
    /// <param name="onlyInsideCalls">Whether to count only mutations within a CALL body.</param>
    /// <param name="cancellationToken">Cancellation observed while walking nested queries.</param>
    /// <returns>True when the stage contains an INSERT, MERGE, SET, REMOVE or DELETE operation.</returns>
    /// <exception cref="System.OperationCanceledException">Nested query inspection was canceled.</exception>
    public bool ContainsWrites(bool onlyInsideCalls = false, CancellationToken cancellationToken = default)
    {
        if (this is not (GqlCallStage or GqlCompositeStage)) { return !onlyInsideCalls && IsMutation(this); }
        var pending = new Stack<(GqlQueryExpression Query, bool CountWrites)>();
        var visited = new HashSet<(GqlQueryExpression, bool)>();
        Push(this, !onlyInsideCalls);
        while (pending.TryPop(out var entry))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (query, countWrites) = entry;
            if (query is null || !visited.Add(entry)) { continue; }
            if (query.Composite is { } composite)
            {
                pending.Push((composite.Right, countWrites));
                pending.Push((composite.Left, countWrites));
                continue;
            }
            var stages = query.Stages;
            foreach (var stage in stages)
            {
                if (countWrites && IsMutation(stage)) { return true; }
                Push(stage, countWrites);
            }
        }
        return false;

        static bool IsMutation(GqlStage stage) =>
            stage is GqlInsertStage or GqlMergeStage or GqlSetStage or GqlRemoveStage or GqlDeleteStage;

        void Push(GqlStage stage, bool countWrites)
        {
            if (stage is GqlCallStage call) { pending.Push((call.Body, true)); }
            if (stage is GqlCompositeStage { Query: { } pair })
            {
                pending.Push((pair.Right, countWrites));
                pending.Push((pair.Left, countWrites));
            }
        }
    }
}
