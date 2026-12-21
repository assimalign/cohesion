using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Describes a column's identity generation mode, start and increment.</summary>
public sealed class SqlIdentityDefinition
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<SqlSequenceOption> _options;

    internal SqlIdentityDefinition(bool isAlways, long start, long increment, SqlSyntaxList<SqlSequenceOption>? options = null)
    {
        IsAlways = isAlways;
        Start = start;
        Increment = increment;
        _options = options ?? [];
    }

    /// <summary>Gets whether explicit assignments are forbidden (GENERATED ALWAYS).</summary>
    public bool IsAlways { get; }
    /// <summary>Gets the first generated value.</summary>
    public long Start { get; }
    /// <summary>Gets the signed increment between generated values.</summary>
    public long Increment { get; }
    /// <summary>Gets explicit sequence options in source order.</summary>
    public IReadOnlyList<SqlSequenceOption> Options => _options;
}
