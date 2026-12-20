using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>One ALTER COLUMN identity operation.</summary>
public sealed class SqlAlterIdentityAction : SqlAlterAction
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<SqlSequenceOption> _options;

    internal SqlAlterIdentityAction(string columnName, string operation, SqlIdentityDefinition? identity = null,
        bool? isAlways = null, SqlSyntaxList<SqlSequenceOption>? options = null, bool ifExists = false)
    { ColumnName = columnName; Operation = operation; Identity = identity; IsAlways = isAlways; _options = options ?? []; IfExists = ifExists; }
    /// <summary>Gets the target column.</summary>
    public string ColumnName { get; }
    /// <summary>Gets ADD, DROP, SET GENERATED or OPTIONS.</summary>
    public string Operation { get; }
    /// <summary>Gets the declaration for ADD GENERATED.</summary>
    public SqlIdentityDefinition? Identity { get; }
    /// <summary>Gets the new generation mode for SET GENERATED.</summary>
    public bool? IsAlways { get; }
    /// <summary>Gets the explicit sequence changes.</summary>
    public IReadOnlyList<SqlSequenceOption> Options => _options;
    /// <summary>Gets whether a missing identity is ignored.</summary>
    public bool IfExists { get; }
}
