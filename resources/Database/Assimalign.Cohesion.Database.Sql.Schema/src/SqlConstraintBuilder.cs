using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Chooses the kind and columns of one named constraint.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlConstraintBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlConstraintBuilder
{
    private readonly SqlTableId _table;
    private readonly string _name;
    private int _kinds;
    private CompiledSchemaKey? _key;
    private CompiledSchemaIndex? _unique;
    private CompiledSchemaConstraint? _check;
    private SqlForeignKeyBuilder? _reference;

    internal SqlConstraintBuilder(SqlTableId table, string name)
    {
        _table = table;
        _name = name;
    }

    /// <summary>
    /// Declares the primary key.
    /// </summary>
    /// <param name="columns">The ordered column names.</param>
    public void PrimaryKey(params string[] columns)
    {
        _kinds++;
        _key = new CompiledSchemaKey(_name, columns ?? []);
    }

    /// <summary>
    /// Enforces uniqueness with an unfiltered unique index.
    /// </summary>
    /// <param name="columns">The ordered column names.</param>
    public void Unique(params string[] columns)
    {
        _kinds++;
        _unique = new CompiledSchemaIndex(_name, columns ?? [], IsUnique: true);
    }

    /// <summary>
    /// Requires a SQL predicate for each row.
    /// </summary>
    /// <param name="sql">The CHECK predicate.</param>
    public void Check(string sql)
    {
        _kinds++;
        _check = new CompiledSchemaConstraint(_name, CompiledSchemaConstraintKind.Check, [], null, [],
            new CompiledSchemaExpression(sql));
    }

    /// <summary>
    /// Declares the referencing side of a foreign key.
    /// </summary>
    /// <param name="columns">The ordered column names.</param>
    /// <returns>The foreign key builder.</returns>
    public SqlForeignKeyBuilder ForeignKey(params string[] columns)
    {
        _kinds++;
        return _reference = new SqlForeignKeyBuilder(_table.Schema, _name, columns ?? []);
    }

    internal void Snapshot(ref CompiledSchemaKey? key, List<CompiledSchemaIndex> indexes,
        List<CompiledSchemaConstraint> constraints, List<SqlSchemaValidationError> errors)
    {
        string path = $"{_table.Path}.constraints.{_name}";
        SqlSchemaCompiler.RequireOne(_kinds, path, ErrorMessages.ConstraintKindMissing, errors);
        if (_key is not null)
        {
            if (key is not null) { SqlSchemaCompiler.Duplicate(path, errors); }
            else { key = _key; }
        }
        else if (_unique is not null) { indexes.Add(_unique); }
        else if (_check is not null) { constraints.Add(_check); }
        else if (_reference?.Snapshot(path, errors) is { } reference) { constraints.Add(reference); }
    }

    private sealed class DebugView
    {
        public DebugView(SqlConstraintBuilder value) => _ = value;
    }
}
