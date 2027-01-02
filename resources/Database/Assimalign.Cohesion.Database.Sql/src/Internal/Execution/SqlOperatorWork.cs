namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Analysis-only counter; absent during ordinary execution.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlOperatorWork")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlOperatorWork.DebugView))]
internal sealed class SqlOperatorWork
{
    internal long IndexEntriesRead { get => WindowTransitions; set => WindowTransitions = value; }
    internal long BaseRowsFetched { get => WindowInverseTransitions; set => WindowInverseTransitions = value; }
    internal long Candidates;
    internal long WindowTransitions;
    internal long WindowInverseTransitions;
    internal long WindowBoundaryVisits;

    // Each entry describes one operator family. Recursive unions reuse otherwise
    // unused window slots so non-recursive ANALYZE retains its allocation size.
    internal long RecursiveIterations { get => WindowTransitions; set => WindowTransitions = value; }
    internal long RecursiveRows { get => WindowInverseTransitions; set => WindowInverseTransitions = value; }

    internal long DistinctOnGroups { get => WindowTransitions; set => WindowTransitions = value; }

    internal long LateralExecutions { get => WindowTransitions; set => WindowTransitions = value; }
    internal long SpatialFallbacks { get => WindowTransitions; set => WindowTransitions = value; }
    internal SqlReadStop TrialStop { get => (SqlReadStop)WindowTransitions; set => WindowTransitions = (long)value; }
    internal long WrittenOrderRuns { get => WindowTransitions; set => WindowTransitions = value; }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlOperatorWork value)
        {
            _ = value;
        }
    }
}
