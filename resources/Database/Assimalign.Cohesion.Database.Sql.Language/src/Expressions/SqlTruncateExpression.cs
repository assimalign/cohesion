using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents TRUNCATE's table list, identity policy and foreign-key policy.</summary>
public sealed class SqlTruncateExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<SqlTruncateTable> _tables;

    internal SqlTruncateExpression(SqlSyntaxList<SqlTruncateTable> tables, bool restartIdentity,
        bool cascade, Location? location) : base(SqlQueryCommandType.Truncate, null, location)
    {
        _tables = tables;
        RestartIdentity = restartIdentity;
        Cascade = cascade;
    }

    /// <summary>Gets the ordered targets, including each written ONLY modifier.</summary>
    public IReadOnlyList<SqlTruncateTable> Tables => _tables;

    /// <summary>Gets whether identity allocation restarts at its declared start; false means CONTINUE IDENTITY.</summary>
    public bool RestartIdentity { get; }

    /// <summary>Gets whether referencing tables join the truncation recursively; false means RESTRICT.</summary>
    public bool Cascade { get; }
}
