using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;

internal sealed class GraphSchemaState
{
    internal GqlGraphTypeCommand Type { get; init; } = new();
    internal IReadOnlyList<GqlSchemaCommand> Indexes { get; init; } = [];
    internal HashSet<(string Kind, string Name)> Owned { get; } = [];

    internal static async ValueTask<GraphSchemaState> ReadAsync(GraphDatabaseSession session, CancellationToken cancellationToken)
    {
        var state = new GraphSchemaState
        {
            Type = await ReadTypeAsync(session, cancellationToken).ConfigureAwait(false),
            Indexes = await ReadIndexesAsync(session, cancellationToken).ConfigureAwait(false)
        };
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SHOW OBJECT OWNERSHIP", cancellationToken: cancellationToken).ConfigureAwait(false);
        await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (row.GetValue(6) is "Schema" && row.GetValue(4) is string kind && kind != "CONSTRAINT")
            {
                state.Owned.Add((kind, (string)row.GetValue(5)!));
            }
        }
        return state;
    }

    private static async ValueTask<GqlGraphTypeCommand> ReadTypeAsync(GraphDatabaseSession session, CancellationToken cancellationToken)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SHOW CURRENT GRAPH TYPE", cancellationToken: cancellationToken).ConfigureAwait(false);
        await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            var statement = (GqlQueryStatement)new GqlQueryParser().Parse((string)row.GetValue(2)!);
            if (statement.Diagnostics.FirstOrDefault() is { } error)
            {
                throw new DatabaseException(error.Message!, statement.Diagnostics);
            }
            return statement.GqlExpression.SchemaCommand!.GraphType!;
        }
        // With no declaration yet there are no elements to compare. No change should create an empty type.
        return new GqlGraphTypeCommand();
    }

    private static async ValueTask<IReadOnlyList<GqlSchemaCommand>> ReadIndexesAsync(
        GraphDatabaseSession session, CancellationToken cancellationToken)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SHOW INDEXES", cancellationToken: cancellationToken).ConfigureAwait(false);
        var rows = new List<IndexRow>();
        await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new IndexRow((string)row.GetValue(2)!, (string)row.GetValue(3)!, (string)row.GetValue(4)!,
                Enum.Parse<GqlIndexMethod>((string)row.GetValue(6)!, ignoreCase: true), row.GetValue(7) is "RELATIONSHIP",
                (string?)row.GetValue(8), (int?)row.GetValue(9), (string?)row.GetValue(10)));
        }

        // SHOW emits one row per definition and property. A full-text index repeats its
        // ordered field list for each label or type. Its name identifies one index to drop.
        var indexes = new List<GqlSchemaCommand>();
        foreach (var group in rows.GroupBy(row => row.Name, StringComparer.Ordinal))
        {
            var first = group.First();
            bool fullText = first.Method == GqlIndexMethod.FullText;
            indexes.Add(new GqlSchemaCommand
            {
                Kind = GqlSchemaObjectKind.Index,
                Name = first.Name,
                Method = first.Method,
                Relationship = first.Relationship,
                Variable = first.Relationship ? "r" : "n",
                Definition = fullText ? null : first.Definition,
                Property = fullText ? null : first.Property,
                Dimension = first.Dimension,
                Similarity = first.Similarity,
                FullText = fullText ? new GqlFullTextIndex(
                    group.Select(row => row.Definition).Distinct(StringComparer.Ordinal).ToArray(),
                    group.Where(row => row.Definition == first.Definition).Select(row => row.Property).ToArray(),
                    first.Analyzer) : null
            });
        }
        return indexes;
    }

    private readonly record struct IndexRow(string Definition, string Name, string Property, GqlIndexMethod Method,
        bool Relationship, string? Analyzer, int? Dimension, string? Similarity);
}
