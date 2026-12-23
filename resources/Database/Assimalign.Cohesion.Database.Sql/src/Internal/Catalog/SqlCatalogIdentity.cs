using System;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Immutable identity generation metadata. Counter state is stored separately.
/// </summary>
internal sealed class SqlCatalogIdentity
{
    public SqlCatalogIdentity(bool isAlways, long start = 1, long increment = 1)
    {
        ArgumentOutOfRangeException.ThrowIfZero(increment);
        IsAlways = isAlways;
        Start = start;
        Increment = increment;
    }

    // Declaration options travel with this facet until the owned sequence is staged.
    // Persisted options belong to the sequence record.
    [global::System.Diagnostics.DebuggerBrowsable(global::System.Diagnostics.DebuggerBrowsableState.Never)]
    internal SqlSequenceOptions? Options { get; init; }

    // Whether explicit assignments are forbidden.
    public bool IsAlways { get; }
    public long Start { get; }
    public long Increment { get; }
}
