using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents a parsed function CREATE statement.</summary>
public sealed class SqlCreateFunctionExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<SqlFunctionParameter> _parameters;
    private readonly SqlSyntaxList<SqlFunctionParameter> _returnColumns;

    internal SqlCreateFunctionExpression(string name, SqlSyntaxList<SqlFunctionParameter> parameters, string returnType, string volatility, bool isStrict, SqlExpression body, Location location)
        : base(SqlQueryCommandType.Create, null, location)
    {
        Name = name;
        _parameters = parameters;
        ReturnType = returnType;
        _returnColumns = [];
        Volatility = volatility;
        IsStrict = isStrict;
        Body = body;
    }

    internal SqlCreateFunctionExpression(string name, SqlSyntaxList<SqlFunctionParameter> parameters,
        string returnType, string volatility, bool isStrict, SqlExpression body, Location location,
        SqlSyntaxList<SqlFunctionParameter>? returnColumns)
        : this(name, parameters, returnType, volatility, isStrict, body, location)
    {
        if (returnColumns is not null) { ReturnType = "TABLE"; _returnColumns = returnColumns; }
    }

    /// <summary>
    /// Gets whether CREATE OR REPLACE may update the existing function with this signature.
    /// </summary>
    public bool OrReplace { get; internal init; }

    /// <summary>Gets the function name.</summary>
    public string Name { get; }

    /// <summary>Gets the ordered parameters.</summary>
    public IReadOnlyList<SqlFunctionParameter> Parameters => _parameters;

    /// <summary>
    /// Gets the declared scalar or SETOF element type, or TABLE for a named result list.
    /// </summary>
    public string ReturnType { get; }

    /// <summary>
    /// Gets whether the declaration returns a set of rows using SETOF or TABLE.
    /// </summary>
    public bool ReturnsSet { get; internal init; }

    /// <summary>
    /// Gets the ordered names and types in RETURNS TABLE, or an empty list for other results.
    /// </summary>
    public IReadOnlyList<SqlFunctionParameter> ReturnColumns => _returnColumns;

    /// <summary>Gets the volatility keyword; VOLATILE by default.</summary>
    public string Volatility { get; }

    /// <summary>
    /// Gets whether a NULL argument bypasses the body.
    /// </summary>
    public bool IsStrict { get; }

    /// <summary>
    /// Gets the body. A set-returning function carries its SELECT in a <see cref="SqlSubqueryExpression"/>.
    /// </summary>
    public SqlExpression Body { get; }
}
