using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Client;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class GraphCatalogReader
{
    public static async ValueTask<GraphCatalog> ReadAsync(GraphConnection connection, CancellationToken cancellationToken = default)
    {
        var labels = await connection.QueryAsync("SHOW LABELS", cancellationToken: cancellationToken).ConfigureAwait(false);
        var relationships = await connection.QueryAsync("SHOW RELATIONSHIP TYPES", cancellationToken: cancellationToken).ConfigureAwait(false);
        var properties = await connection.QueryAsync("SHOW PROPERTY KEYS", cancellationToken: cancellationToken).ConfigureAwait(false);
        var indexes = await connection.QueryAsync("SHOW INDEXES", cancellationToken: cancellationToken).ConfigureAwait(false);
        var constraints = await connection.QueryAsync("SHOW CONSTRAINTS", cancellationToken: cancellationToken).ConfigureAwait(false);
        var graphType = await connection.QueryAsync("SHOW CURRENT GRAPH TYPE", cancellationToken: cancellationToken).ConfigureAwait(false);
        var type = graphType.Count == 0 ? null : new GraphTypeMetadata(Text(graphType[0], "MODE"), Text(graphType[0], "DEFINITION"));

        var propertiesByDefinition = properties.ToLookup(
            row => (Text(row, "DEFINITION_TYPE"), (Guid)row["DEFINITION_ID"]!),
            row => new GraphPropertyMetadata(Text(row, "PROPERTY_KEY"), row["DATA_TYPE"] as string, (bool)row["IS_REQUIRED"]!));

        return new GraphCatalog(
            [.. labels.Select(row => ReadDefinition(row, "LABEL", "LABEL_ID", "LABEL_NAME"))],
            [.. relationships.Select(row => ReadDefinition(row, "RELATIONSHIP TYPE", "RELATIONSHIP_TYPE_ID", "RELATIONSHIP_TYPE_NAME"))],
            [.. indexes.GroupBy(row => Text(row, "INDEX_NAME"), StringComparer.Ordinal).Select(ReadIndex)],
            [.. constraints.Select(row => new GraphConstraintMetadata(Text(row, "DATABASE_NAME"), Text(row, "DEFINITION_TYPE"),
                (Guid)row["DEFINITION_ID"]!, Text(row, "DEFINITION_NAME"), Text(row, "CONSTRAINT_NAME"), Text(row, "PROPERTY_KEY"),
                row["DATA_TYPE"] as string, (bool)row["IS_REQUIRED"]!))], type);

        GraphDefinitionMetadata ReadDefinition(GraphRow row, string kind, string idColumn, string nameColumn)
        {
            var id = (Guid)row[idColumn]!;
            return new GraphDefinitionMetadata(Text(row, "DATABASE_NAME"), id, Text(row, nameColumn),
                [.. propertiesByDefinition[(kind, id)]]);
        }
    }

    private static GraphIndexMetadata ReadIndex(IGrouping<string, GraphRow> rows)
    {
        // SHOW INDEXES repeats the database-wide name for every owner and property pair.
        // LABEL_ID and LABEL_NAME also identify relationship types.
        var first = rows.First();
        return new GraphIndexMetadata(Text(first, "DATABASE_NAME"), rows.Key, Text(first, "INDEX_KIND"), Text(first, "ELEMENT_KIND"),
            [.. rows.DistinctBy(row => Text(row, "LABEL_NAME"), StringComparer.Ordinal)
                .Select(row => ((Guid)row["LABEL_ID"]!, Text(row, "LABEL_NAME")))],
            [.. rows.Select(row => Text(row, "PROPERTY_KEY")).Distinct(StringComparer.Ordinal)],
            (bool)first["IS_UNIQUE"]!, first["ANALYZER"] as string, (int?)first["DIMENSION"], first["SIMILARITY"] as string);
    }

    private static string Text(GraphRow row, string column) => (string)row[column]!;
}
