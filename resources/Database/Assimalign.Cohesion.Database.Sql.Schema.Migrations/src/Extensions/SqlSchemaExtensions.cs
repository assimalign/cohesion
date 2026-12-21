using System;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations;

/// <summary>Declares a database schema whose changes run as resumable SQL scripts during the engine build.</summary>
public static partial class SqlSchemaExtensions
{
    private static readonly ConditionalWeakTable<SqlDatabaseBuilder, SqlSchema> _declarations = new();

    extension(SqlDatabaseBuilder builder)
    {
        /// <summary>Declares the database's schema inline.</summary>
        /// <param name="declare">Configures the schema and its destructive-change policy.</param>
        /// <returns>The database builder.</returns>
        /// <exception cref="ArgumentNullException">The builder or callback is null.</exception>
        /// <exception cref="InvalidOperationException">The build has begun or a schema was already declared.</exception>
        /// <remarks>
        /// Each statement commits independently. New columns append regardless of declaration order.
        /// Use explicit column lists because SELECT * and positional INSERT follow physical column order.
        /// </remarks>
        public SqlDatabaseBuilder Schema(Action<SqlSchemaBuilder> declare)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(declare);
            if (_declarations.TryGetValue(builder, out _)) { throw Duplicate(builder); }
            return Register(builder, SqlSchema.Create(builder.Name, declare));
        }

        /// <summary>Declares a reusable schema for this database.</summary>
        /// <param name="schema">The immutable schema for the same database name.</param>
        /// <returns>The database builder.</returns>
        /// <exception cref="ArgumentNullException">The builder or schema is null.</exception>
        /// <exception cref="ArgumentException">The schema names a different database.</exception>
        /// <exception cref="InvalidOperationException">The build has begun or a schema was already declared.</exception>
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

    private static SqlDatabaseBuilder Register(SqlDatabaseBuilder builder, SqlSchema schema)
    {
        if (new DatabaseName(schema.Name) != builder.Name)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.SchemaNameMismatch, schema.Name, builder.Name), nameof(schema));
        }
        if (!_declarations.TryAdd(builder, schema)) { throw Duplicate(builder); }
        try
        {
            // Read the final provisioning mode at build, even when it was set after Schema.
            return builder.Scripts((session, receipts, token) =>
                SqlSchemaSupplier.SupplyAsync(session, receipts, schema, builder.Provisioning, token));
        }
        catch
        {
            _declarations.Remove(builder);
            throw;
        }
    }
}
