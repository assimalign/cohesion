using System;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// An immutable database schema declaration made from application-owned C#: the schema of one
/// logical database, as <see cref="Create"/> recorded it, ready to <see cref="Compile()"/>.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlSchema {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Schema.SqlSchema.DebugView))]
public sealed class SqlSchema
{
    private readonly SqlSchemaDeclaration _declaration;
    private SqlCompiledSchema? _compiled;

    /// <summary>
    /// Initializes a schema over a completed declaration.
    /// </summary>
    /// <param name="declaration">The declaration <see cref="SqlDatabaseSchemaBuilder"/> completed.</param>
    internal SqlSchema(SqlSchemaDeclaration declaration)
    {
        _declaration = declaration;
    }

    /// <summary>
    /// Gets the logical database name the schema targets.
    /// </summary>
    public string Name => _declaration.Name;

    /// <summary>
    /// Gets the declaration the schema compiler reads.
    /// </summary>
    internal SqlSchemaDeclaration Declaration => _declaration;

    /// <summary>
    /// Validates the declaration and lowers it into the SQL engine's stable compiled schema.
    /// The immutable result is retained for subsequent calls.
    /// </summary>
    /// <returns>The validated, immutable compiled schema, with a deterministic content hash.</returns>
    /// <exception cref="SqlSchemaValidationException">The declaration is not valid.</exception>
    public SqlCompiledSchema Compile() => _compiled ??= SqlSchemaCompiler.Compile(this);

    /// <summary>
    /// Declares and compiles a SQL schema in one step. Equivalent to calling
    /// <see cref="Create(string, Action{SqlDatabaseSchemaBuilder})"/> and compiling the result.
    /// </summary>
    /// <param name="name">The database name the schema targets.</param>
    /// <param name="configure">The callback that declares the schema.</param>
    /// <returns>The validated, immutable compiled schema.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="configure"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> breaks the database name rule.</exception>
    /// <exception cref="SqlSchemaValidationException">The declaration is not valid.</exception>
    public static SqlCompiledSchema Compile(string name, Action<SqlDatabaseSchemaBuilder> configure)
        => Create(name, configure).Compile();

    /// <summary>
    /// Builds the schema for a logical database.
    /// </summary>
    /// <param name="name">The logical database name.</param>
    /// <param name="configure">Declares the schema.</param>
    /// <returns>The completed schema declaration.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> breaks the database name rule.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="name"/> or <paramref name="configure"/> is null.</exception>
    public static SqlSchema Create(string name, Action<SqlDatabaseSchemaBuilder> configure)
    {
        var builder = SqlDatabaseSchemaBuilder.Create(name);
        ArgumentNullException.ThrowIfNull(configure);
        configure(builder);
        return builder.Build();
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Schema.SqlSchema _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Schema.SqlSchema value)
        {
            _target = value;
        }

        public string Name => _target.Name;
    }
}
