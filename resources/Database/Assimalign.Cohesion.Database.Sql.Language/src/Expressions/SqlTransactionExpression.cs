using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents transaction control, including savepoints, isolation, constraint timing and DISCARD ALL.</summary>
public sealed class SqlTransactionExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<SqlTransactionIsolationLevel> _isolationLevels;
    private readonly SqlSyntaxList<(string? SchemaName, string Name)> _constraintNames;

    internal SqlTransactionExpression(SqlQueryCommandType commandType, Location location,
        SqlSyntaxList<SqlTransactionIsolationLevel>? isolationLevels = null, string? savepointName = null)
        : base(commandType, null, location)
    {
        SavepointName = savepointName;
        _isolationLevels = savepointName is null ? isolationLevels ?? [] : [];
        _constraintNames = [];
    }

    internal SqlTransactionExpression(Location location, SqlSyntaxList<(string? SchemaName, string Name)> constraintNames,
        bool deferConstraints)
        : base(SqlQueryCommandType.SetConstraints, null, location)
    {
        _isolationLevels = [];
        _constraintNames = constraintNames;
        DeferConstraints = deferConstraints;
    }

    /// <summary>Gets the normalized savepoint identifier, or null for another control.</summary>
    public string? SavepointName { get; }

    /// <summary>Gets the isolation modes in source order. Repeated modes use the last level.</summary>
    public IReadOnlyList<SqlTransactionIsolationLevel> IsolationLevels => _isolationLevels;

    /// <summary>Gets the constraint names in source order, with an optional schema for each. An empty list selects ALL for SET CONSTRAINTS.</summary>
    public IReadOnlyList<(string? SchemaName, string Name)> ConstraintNames => _constraintNames;

    /// <summary>Gets whether SET CONSTRAINTS requests DEFERRED.</summary>
    public bool DeferConstraints { get; }
}
