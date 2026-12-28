using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Declares the tables of one SQL schema.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlSchemaBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlSchemaBuilder
{
    private readonly string _name;
    private readonly List<SqlTableBuilder> _tables;

    internal SqlSchemaBuilder(string name, List<SqlTableBuilder> tables)
    {
        _name = name;
        _tables = tables;
    }

    /// <summary>
    /// Declares a table.
    /// </summary>
    /// <param name="name">The unqualified table name.</param>
    /// <param name="configure">Declares columns, constraints and indexes.</param>
    /// <exception cref="ArgumentNullException">The callback is null.</exception>
    public void Table(string name, Action<SqlTableBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var table = new SqlTableBuilder(_name, name);
        _tables.Add(table);
        configure(table);
    }

    private sealed class DebugView
    {
        public DebugView(SqlSchemaBuilder value) => _ = value;
    }
}
