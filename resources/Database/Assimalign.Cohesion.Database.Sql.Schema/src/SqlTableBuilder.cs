using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Declares the columns, constraints and indexes of one table.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlTableBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlTableBuilder
{
    private readonly SqlTableId _id;
    private readonly List<SqlColumnBuilder> _columns = [];
    private readonly List<SqlConstraintBuilder> _constraints = [];
    private readonly List<SqlIndexBuilder> _indexes = [];

    internal SqlTableBuilder(string schema, string name) => _id = new SqlTableId(schema, name ?? string.Empty);

    /// <summary>
    /// Declares a nullable column.
    /// </summary>
    /// <param name="name">The column name.</param>
    /// <returns>The column builder.</returns>
    public SqlColumnBuilder Column(string name)
    {
        var column = new SqlColumnBuilder(name);
        _columns.Add(column);
        return column;
    }

    /// <summary>
    /// Declares a named constraint.
    /// </summary>
    /// <param name="name">The constraint name.</param>
    /// <returns>The constraint builder.</returns>
    public SqlConstraintBuilder Constraint(string name)
    {
        var constraint = new SqlConstraintBuilder(_id, name);
        _constraints.Add(constraint);
        return constraint;
    }

    /// <summary>
    /// Declares a secondary index.
    /// </summary>
    /// <param name="name">The index name.</param>
    /// <returns>The index builder.</returns>
    public SqlIndexBuilder Index(string name)
    {
        var index = new SqlIndexBuilder(name);
        _indexes.Add(index);
        return index;
    }

    internal SqlSchemaTable Snapshot(List<SqlSchemaValidationError> errors)
    {
        var columns = _columns.Select(column => column.Snapshot(_id.Path, errors)).ToArray();
        var indexes = _indexes.Select(index => index.Snapshot(_id, errors)).ToList();
        var constraints = new List<CompiledSchemaConstraint>();
        CompiledSchemaKey? key = null;
        foreach (var constraint in _constraints)
        {
            constraint.Snapshot(ref key, indexes, constraints, errors);
        }
        return new SqlSchemaTable(_id, columns, key, indexes, constraints);
    }

    private sealed class DebugView
    {
        public DebugView(SqlTableBuilder value) => _ = value;
    }
}
