using System;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations;

/// <summary>
/// Declares a database schema whose changes run as resumable SQL scripts during the engine build.
/// </summary>
/// <remarks>
/// The first schema declaration, including a domain or destructive change option, excludes
/// <c>ChangeLog</c> on the same database. The schema check for authored changes is not built yet.
/// </remarks>
public static partial class SqlSchemaExtensions
{
    private sealed record Registration(SqlDatabaseSchemaBuilder? Declaration);

    private static readonly ConditionalWeakTable<SqlDatabaseBuilder, Registration> _declarations = new();

    internal static bool HasDeclaration(SqlDatabaseBuilder builder) => _declarations.TryGetValue(builder, out _);

    extension(SqlDatabaseBuilder builder)
    {
        /// <summary>
        /// Declares tables in dbo.
        /// </summary>
        /// <param name="declare">Declares the tables.</param>
        /// <returns>The database builder.</returns>
        /// <exception cref="ArgumentNullException">The builder or callback is null.</exception>
        /// <exception cref="InvalidOperationException">The database is frozen, already complete or already declares dbo or a change log.</exception>
        public SqlDatabaseBuilder Schema(Action<SqlSchemaBuilder> declare) => builder.Schema("dbo", declare);

        /// <summary>
        /// Declares tables in a named SQL schema.
        /// </summary>
        /// <param name="name">The SQL schema name.</param>
        /// <param name="declare">Declares the tables.</param>
        /// <returns>The database builder.</returns>
        /// <exception cref="ArgumentNullException">The builder or callback is null.</exception>
        /// <exception cref="InvalidOperationException">The database is frozen, already complete or already declares this schema or a change log.</exception>
        public SqlDatabaseBuilder Schema(string name, Action<SqlSchemaBuilder> declare)
        {
            ArgumentNullException.ThrowIfNull(declare);
            Declaration(builder).Schema(name, declare);
            return builder;
        }

        /// <summary>
        /// Declares a domain shared by all schemas of the database.
        /// </summary>
        /// <param name="name">The domain name.</param>
        /// <returns>The domain builder.</returns>
        /// <exception cref="ArgumentNullException">The builder is null.</exception>
        /// <exception cref="InvalidOperationException">The database is frozen or already has a complete declaration or a change log.</exception>
        public SqlDomainBuilder Domain(string name) => Declaration(builder).Domain(name);

        /// <summary>
        /// Permits destructive changes for the entire database declaration.
        /// </summary>
        /// <returns>The database builder.</returns>
        /// <exception cref="ArgumentNullException">The builder is null.</exception>
        /// <exception cref="InvalidOperationException">The database is frozen or already has a complete declaration or a change log.</exception>
        public SqlDatabaseBuilder AllowDestructiveChanges()
        {
            Declaration(builder).AllowDestructiveChanges();
            return builder;
        }

        /// <summary>Declares a reusable schema for this database.</summary>
        /// <param name="schema">The immutable schema for the same database name.</param>
        /// <returns>The database builder.</returns>
        /// <exception cref="ArgumentNullException">The builder or schema is null.</exception>
        /// <exception cref="ArgumentException">The schema names a different database.</exception>
        /// <exception cref="InvalidOperationException">The build has begun or a schema or change log was already declared.</exception>
        /// <remarks>
        /// Each statement commits independently. New columns append regardless of declaration order.
        /// Use explicit column lists because SELECT * and positional INSERT follow physical column order.
        /// </remarks>
        public SqlDatabaseBuilder Schema(SqlSchema schema)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(schema);
            return Register(builder, schema);
        }
    }

    extension(SqlDatabaseEngineBuilder builder)
    {
        /// <summary>Declares a database named by its schema and registers its script supplier.</summary>
        /// <param name="schema">The schema to apply.</param>
        /// <returns>The engine builder.</returns>
        /// <exception cref="ArgumentNullException">The builder or schema is null.</exception>
        /// <exception cref="InvalidOperationException">The build has begun or the database is already declared.</exception>
        public SqlDatabaseEngineBuilder AddDatabase(SqlSchema schema)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(schema);
            return builder.AddDatabase(schema.Name, database => Register(database, schema));
        }
    }

    private static InvalidOperationException Duplicate(SqlDatabaseBuilder builder)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaAlreadyDeclared, builder.Name));

    private static SqlDatabaseSchemaBuilder Declaration(SqlDatabaseBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (_declarations.TryGetValue(builder, out var existing))
        {
            // Reuse the engine's mutation guard even when the supplier is already registered.
            builder.Provisioning = builder.Provisioning;
            return existing.Declaration ?? throw Duplicate(builder);
        }
        var declaration = SqlDatabaseSchemaBuilder.Create(builder.Name);
        Register(builder, new Registration(declaration), declaration.Build);
        return declaration;
    }

    private static SqlDatabaseBuilder Register(SqlDatabaseBuilder builder, SqlSchema schema)
    {
        if (_declarations.TryGetValue(builder, out _)) { throw Duplicate(builder); }
        if (new DatabaseName(schema.Name) != builder.Name)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.SchemaNameMismatch, schema.Name, builder.Name), nameof(schema));
        }
        return Register(builder, new Registration(null), () => schema);
    }

    private static SqlDatabaseBuilder Register(SqlDatabaseBuilder builder, Registration registration, Func<SqlSchema> finish)
    {
        if (SqlChangeLogExtensions.HasDeclaration(builder))
        { throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ChangeSchemaUnavailable, builder.Name)); }
        if (!_declarations.TryAdd(builder, registration)) { throw Duplicate(builder); }
        try
        {
            // Read the final provisioning mode at build, even when it was set after Schema.
            return builder.Scripts((session, receipts, token) =>
                SqlSchemaSupplier.SupplyAsync(session, receipts, finish(), builder.Provisioning, token));
        }
        catch
        {
            _declarations.Remove(builder);
            throw;
        }
    }
}
