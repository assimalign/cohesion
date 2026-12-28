using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Declares the schemas, domains and migration policy of one database.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlDatabaseSchemaBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlDatabaseSchemaBuilder
{
    private readonly string _name;
    private readonly HashSet<string> _schemas = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SqlDomainBuilder> _domains = [];
    private readonly List<SqlTableBuilder> _tables = [];
    private bool _destructive;

    internal SqlDatabaseSchemaBuilder(string name) => _name = name;

    /// <summary>
    /// Starts a declaration that can be assembled across several calls.
    /// </summary>
    /// <param name="name">The database name.</param>
    /// <returns>The database schema builder.</returns>
    /// <exception cref="ArgumentException">The database name is invalid.</exception>
    public static SqlDatabaseSchemaBuilder Create(string name)
    {
        DatabaseFileNames.ThrowIfInvalid(name);
        return new SqlDatabaseSchemaBuilder(name);
    }

    /// <summary>
    /// Takes an immutable snapshot of the current declaration.
    /// </summary>
    /// <returns>The declaration to compile or supply to the engine.</returns>
    public SqlSchema Build()
    {
        var errors = new List<SqlSchemaValidationError>();
        var types = _domains.Select(domain => domain.Snapshot(errors)).ToArray();
        var tables = _tables.Select(table => table.Snapshot(errors)).ToArray();
        return new SqlSchema(new SqlSchemaDeclaration(_name, _destructive,
            _schemas.Where(name => name != "dbo").ToArray(), types, tables, errors));
    }

    /// <summary>
    /// Declares tables in dbo.
    /// </summary>
    /// <param name="configure">Declares the tables.</param>
    /// <exception cref="ArgumentNullException">The callback is null.</exception>
    /// <exception cref="InvalidOperationException">dbo was already declared.</exception>
    public void Schema(Action<SqlSchemaBuilder> configure) => Schema("dbo", configure);

    /// <summary>
    /// Declares a SQL schema, including an empty schema.
    /// </summary>
    /// <param name="name">The SQL schema name.</param>
    /// <param name="configure">Declares the tables.</param>
    /// <exception cref="ArgumentNullException">The callback is null.</exception>
    /// <exception cref="InvalidOperationException">The schema was already declared.</exception>
    public void Schema(string name, Action<SqlSchemaBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        name = SqlTableId.Normalize(name);
        if (!_schemas.Add(name))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateSchema, name));
        }
        configure(new SqlSchemaBuilder(name, _tables));
    }

    /// <summary>
    /// Declares a database-wide domain.
    /// </summary>
    /// <param name="name">The domain name.</param>
    /// <returns>The domain builder.</returns>
    public SqlDomainBuilder Domain(string name)
    {
        var domain = new SqlDomainBuilder(name);
        _domains.Add(domain);
        return domain;
    }

    /// <summary>
    /// Allows destructive changes when migrating to this declaration.
    /// </summary>
    public void AllowDestructiveChanges() => _destructive = true;

    private sealed class DebugView
    {
        public DebugView(SqlDatabaseSchemaBuilder value) => _ = value;
    }
}
