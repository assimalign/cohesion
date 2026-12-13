using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents a parsed function CREATE statement.</summary>
public sealed class SqlCreateFunctionExpression : SqlQueryExpression
{
    // Keep scalar CREATE's existing result slot. TABLE carries the columns there instead.
    private readonly object _result;

    internal SqlCreateFunctionExpression(string name, IReadOnlyList<SqlFunctionParameter> parameters, string returnType, string volatility, bool isStrict, SqlExpression body, Location location)
        : base(SqlQueryCommandType.Create, null, location)
    {
        Name = name;
        Parameters = Array.AsReadOnly(parameters.ToArray());
        _result = returnType;
        Volatility = volatility;
        IsStrict = isStrict;
        Body = body;
    }

    internal SqlCreateFunctionExpression(string name, IReadOnlyList<SqlFunctionParameter> parameters,
        string returnType, string volatility, bool isStrict, SqlExpression body, Location location,
        IReadOnlyList<SqlFunctionParameter>? returnColumns)
        : this(name, parameters, returnType, volatility, isStrict, body, location)
    {
        if (returnColumns is not null) { _result = returnColumns; }
    }

    /// <summary>
    /// Gets whether CREATE OR REPLACE may update the existing function with this signature.
    /// </summary>
    public bool OrReplace { get; internal init; }

    /// <summary>Gets the function name.</summary>
    public string Name { get; }

    /// <summary>Gets the ordered parameters.</summary>
    public IReadOnlyList<SqlFunctionParameter> Parameters { get; }

    /// <summary>
    /// Gets the declared scalar or SETOF element type, or TABLE for a named result list.
    /// </summary>
    public string ReturnType => _result as string ?? "TABLE";

    /// <summary>
    /// Gets whether the declaration returns a set of rows using SETOF or TABLE.
    /// </summary>
    public bool ReturnsSet { get; internal init; }

    /// <summary>
    /// Gets the ordered names and types in RETURNS TABLE, or an empty list for other results.
    /// </summary>
    public IReadOnlyList<SqlFunctionParameter> ReturnColumns => _result as IReadOnlyList<SqlFunctionParameter> ?? [];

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
