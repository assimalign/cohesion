using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Selects the target key of a foreign key.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlForeignKeyBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlForeignKeyBuilder
{
    private readonly string _schema;
    private readonly string _name;
    private readonly string[] _columns;
    private SqlReferenceBuilder? _reference;
    private int _count;

    internal SqlForeignKeyBuilder(string schema, string name, string[] columns)
    {
        _schema = schema;
        _name = name;
        _columns = [.. columns];
    }

    /// <summary>
    /// References a key in the referencing table's schema.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="column">The referenced column.</param>
    /// <returns>The referential action builder.</returns>
    public SqlReferenceBuilder References(string table, string column)
        => References(_schema, table, [column]);

    /// <summary>
    /// References a key in the named schema.
    /// </summary>
    /// <param name="schema">The target schema.</param>
    /// <param name="table">The target table.</param>
    /// <param name="column">The referenced column.</param>
    /// <returns>The referential action builder.</returns>
    public SqlReferenceBuilder References(string schema, string table, string column)
        => References(schema, table, [column]);

    /// <summary>
    /// References a key in the referencing table's schema.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="columns">The referenced columns in matching order.</param>
    /// <returns>The referential action builder.</returns>
    public SqlReferenceBuilder References(string table, string[] columns)
        => References(_schema, table, columns);

    /// <summary>
    /// References a key in the named schema.
    /// </summary>
    /// <param name="schema">The target schema.</param>
    /// <param name="table">The target table.</param>
    /// <param name="columns">The referenced columns in matching order.</param>
    /// <returns>The referential action builder.</returns>
    public SqlReferenceBuilder References(string schema, string table, string[] columns)
    {
        _count++;
        return _reference = new SqlReferenceBuilder(new CompiledSchemaConstraint(
            _name, CompiledSchemaConstraintKind.Reference, _columns, table, columns ?? [],
            ReferencedSchema: SqlTableId.Normalize(schema)));
    }

    internal CompiledSchemaConstraint? Snapshot(string path, List<SqlSchemaValidationError> errors)
    {
        SqlSchemaCompiler.RequireOne(_count, path, ErrorMessages.ReferenceMissing, errors);
        return _reference?.Constraint;
    }

    private sealed class DebugView
    {
        public DebugView(SqlForeignKeyBuilder value) => _ = value;
    }
}
