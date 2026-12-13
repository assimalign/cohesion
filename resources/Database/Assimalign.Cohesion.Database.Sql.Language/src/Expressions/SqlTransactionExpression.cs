using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents transaction control, including savepoints, isolation, constraint timing and DISCARD ALL.</summary>
public sealed class SqlTransactionExpression : SqlQueryExpression
{
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    private readonly object? _operand;

    internal SqlTransactionExpression(SqlQueryCommandType commandType, Location location,
        IReadOnlyList<SqlTransactionIsolationLevel>? isolationLevels = null, string? savepointName = null)
        : base(commandType, null, location)
    {
        _operand = (object?)savepointName ?? isolationLevels;
    }

    internal SqlTransactionExpression(Location location, IReadOnlyList<(string? SchemaName, string Name)> constraintNames,
        bool deferConstraints)
        : base(SqlQueryCommandType.SetConstraints, null, location)
    {
        _operand = constraintNames;
        DeferConstraints = deferConstraints;
    }

    /// <summary>Gets the normalized savepoint identifier, or null for another control.</summary>
    public string? SavepointName => _operand as string;

    /// <summary>Gets the isolation modes in source order. Repeated modes use the last level.</summary>
    public IReadOnlyList<SqlTransactionIsolationLevel> IsolationLevels =>
        _operand as IReadOnlyList<SqlTransactionIsolationLevel> ?? Array.Empty<SqlTransactionIsolationLevel>();

    /// <summary>Gets the constraint names in source order, with an optional schema for each. An empty list selects ALL for SET CONSTRAINTS.</summary>
    public IReadOnlyList<(string? SchemaName, string Name)> ConstraintNames =>
        _operand as IReadOnlyList<(string?, string)> ?? Array.Empty<(string?, string)>();

    /// <summary>Gets whether SET CONSTRAINTS requests DEFERRED.</summary>
    public bool DeferConstraints { get; }
}
