using System;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations;

/// <summary>
/// Applies a graph declaration by comparing it with the database at engine startup.
/// </summary>
public static partial class GraphSchemaExtensions
{
    private static readonly ConditionalWeakTable<GraphDatabaseBuilder, GraphSchema> _declarations = new();

    extension(GraphDatabaseBuilder builder)
    {
        /// <summary>
        /// Declares the graph elements and indexes for this database.
        /// </summary>
        /// <param name="declare">Configures the declaration once, during registration.</param>
        /// <returns>The database builder.</returns>
        /// <remarks>
        /// The comparison occupies one script callback. Register a data repair before it
        /// when existing values must change to satisfy a new rule.
        /// </remarks>
        /// <exception cref="ArgumentNullException">The builder or callback is null.</exception>
        /// <exception cref="GraphSchemaException">The declaration has errors.</exception>
        /// <exception cref="InvalidOperationException">The build has begun or a schema is already registered.</exception>
        public GraphDatabaseBuilder Schema(Action<GraphSchemaBuilder> declare)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(declare);
            if (_declarations.TryGetValue(builder, out _)) { throw Duplicate(builder); }
            return Register(builder, GraphSchema.Create(builder.Name, declare));
        }

        /// <summary>
        /// Registers a reusable declaration for this database.
        /// </summary>
        /// <param name="schema">The desired graph elements and indexes.</param>
        /// <returns>The database builder.</returns>
        /// <remarks>
        /// The declaration manages all owned elements and indexes, including those made
        /// by other scripts. Each statement commits separately. Verify rejects pending work.
        /// </remarks>
        /// <exception cref="ArgumentNullException">The builder or schema is null.</exception>
        /// <exception cref="ArgumentException">The schema names a different database.</exception>
        /// <exception cref="InvalidOperationException">The build has begun or a schema is already registered.</exception>
        public GraphDatabaseBuilder Schema(GraphSchema schema)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(schema);
            return Register(builder, schema);
        }
    }

    extension(GraphDatabaseEngineBuilder builder)
    {
        /// <summary>
        /// Declares the database named by the schema and registers its startup comparison.
        /// </summary>
        /// <param name="schema">The declaration to apply.</param>
        /// <returns>The engine builder.</returns>
        /// <exception cref="ArgumentNullException">The builder or schema is null.</exception>
        /// <exception cref="ArgumentException">The database name is invalid.</exception>
        /// <exception cref="InvalidOperationException">The build has begun or the database is already declared.</exception>
        public GraphDatabaseEngineBuilder AddDatabase(GraphSchema schema)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(schema);
            return builder.AddDatabase(schema.Name, database => Register(database, schema));
        }
    }

    private static InvalidOperationException Duplicate(GraphDatabaseBuilder builder)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaAlreadyDeclared, builder.Name));

    private static GraphDatabaseBuilder Register(GraphDatabaseBuilder builder, GraphSchema schema)
    {
        if (schema.Name != builder.Name)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.SchemaNameMismatch, schema.Name, builder.Name), nameof(schema));
        }
        if (!_declarations.TryAdd(builder, schema)) { throw Duplicate(builder); }
        try
        {
            return builder.Script(async (session, token) =>
            {
                var state = await GraphSchemaState.ReadAsync(session, token).ConfigureAwait(false);
                return GraphSchemaComparison.Compare(schema, state);
            });
        }
        catch (InvalidOperationException)
        {
            _declarations.Remove(builder);
            throw;
        }
    }
}
