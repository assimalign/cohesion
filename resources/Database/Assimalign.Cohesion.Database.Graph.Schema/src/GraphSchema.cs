using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema;

/// <summary>
/// An immutable declaration of a graph database, ready to run as GQL.
/// </summary>
public sealed class GraphSchema
{
    internal GraphSchema(DatabaseName name, IReadOnlyList<GqlSchemaCommand> statements)
    {
        Name = name;
        Statements = statements;
    }

    /// <summary>
    /// Gets the name of the database the declaration describes.
    /// </summary>
    public DatabaseName Name { get; }

    /// <summary>
    /// Gets the statements for an empty database in execution order. A nonempty declaration
    /// adds the graph type's elements together, then creates indexes in declaration order.
    /// </summary>
    public IReadOnlyList<GqlSchemaCommand> Statements { get; }

    /// <summary>
    /// Declares and validates the schema of one graph database.
    /// </summary>
    /// <param name="name">The database name.</param>
    /// <param name="configure">Declares the nodes, edges and indexes.</param>
    /// <returns>The validated schema, independent of the builders.</returns>
    /// <exception cref="ArgumentNullException">The name or callback is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="GraphSchemaException">The declaration has errors. Each has a CG03101 diagnostic.</exception>
    public static GraphSchema Create(string name, Action<GraphSchemaBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new GraphSchemaBuilder();
        configure(builder);
        return builder.Build(name);
    }
}
