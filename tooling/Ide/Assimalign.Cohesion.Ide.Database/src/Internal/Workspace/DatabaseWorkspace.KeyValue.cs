using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed partial class DatabaseWorkspace
{
    private ToolNodeId? _keyValueFunctionsFolder;

    private async ValueTask<IReadOnlyList<ToolNode>> GetKeySpacesAsync(CancellationToken cancellationToken = default)
    {
        var connection = await _session.ConnectAsync<KeyValueConnection>(cancellationToken).ConfigureAwait(false);
        var spaces = await connection.GetKeySpacesAsync(cancellationToken).ConfigureAwait(false);
        var children = new List<ToolNode>(spaces.Count);
        foreach (var space in spaces)
        {
            string? spaceId = Number(space.KeySpaceId);
            ToolNodeId id = $"{_database.Id}/keyspaces/{spaceId}";
            _catalogChildren[id] = [];
            children.Add(new ToolNode(id, space.PrimaryIndexName, "key", false, "keyspace", [],
                space.IndexKind + (space.IsUnique ? ", unique" : ""), Properties(
                    ("Database", space.DatabaseName), ("Key space ID", spaceId),
                    ("Entry space format version", Number(space.EntrySpaceFormatVersion)),
                    ("Primary index", space.PrimaryIndexName), ("Index kind", space.IndexKind), ("Unique", YesNo(space.IsUnique)))));
        }
        return children;
    }

    private ToolNode KeyValueFunctionsFolder(ToolNodeId system)
    {
        ToolNodeId id = $"{system}/functions";
        _keyValueFunctionsFolder = id;
        return new ToolNode(id, "Functions", "folder", true, "functions", []);
    }

    private async ValueTask<ToolNode> GetKeyValueStatisticsAsync(ToolNodeId system, CancellationToken cancellationToken = default)
    {
        var connection = await _session.ConnectAsync<KeyValueConnection>(cancellationToken).ConfigureAwait(false);
        var statistics = await connection.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);

        string entries = statistics.EntryCount.ToString("N0", CultureInfo.InvariantCulture);
        string bytes = statistics.ApproximateBytes.ToString("N0", CultureInfo.InvariantCulture);
        string size = Bytes.FormatSize(statistics.ApproximateBytes, binary: true);
        string count = statistics.EntryCount == 1 ? "1 entry" : $"{entries} entries";
        return new ToolNode($"{system}/statistics", "Statistics", "system", false, "statistics", [],
            $"{count} · {size}", Properties(("Entries", entries), ("Key and value bytes", bytes), ("Approximate size", size)));
    }

    private async ValueTask<IReadOnlyList<ToolNode>> GetKeyValueFunctionsAsync(ToolNodeId folder,
        CancellationToken cancellationToken = default)
    {
        var connection = await _session.ConnectAsync<KeyValueConnection>(cancellationToken).ConfigureAwait(false);
        var functions = await connection.GetFunctionsAsync(cancellationToken).ConfigureAwait(false);

        return [.. functions.Select(function =>
        {
            string name = function.Name.Value;
            string parameters = string.Join(", ", function.ParameterTypes.Select(FunctionTypeName));
            string returns = FunctionTypeName(function.ReturnType);
            string signature = $"{name}({DisplayTypes(parameters)})";
            return new ToolNode($"{folder}/{Uri.EscapeDataString(signature)}", $"{signature} → {DisplayTypes(returns)}",
                "function", false, "function", [], Properties: Properties(("Function name", name), ("Parameters", parameters),
                    ("Returns", returns), ("Called on null input", YesNo(function.CalledOnNullInput))));
        })];
    }

    // SQL sends its native function type names as text. Key-Value sends the corresponding storage types.
    private static string FunctionTypeName(DatabaseType type) => type switch
    {
        DatabaseType.Int8 => "TINYINT",
        DatabaseType.Int16 => "SMALLINT",
        DatabaseType.Int32 => "INTEGER",
        DatabaseType.Int64 => "BIGINT",
        DatabaseType.Float32 => "REAL",
        DatabaseType.Float64 => "DOUBLE",
        DatabaseType.Decimal => "NUMERIC",
        DatabaseType.String => "TEXT",
        DatabaseType.DateTime => "TIMESTAMP",
        DatabaseType.DateTimeOffset => "TIMESTAMPTZ",
        DatabaseType.TimeSpan => "INTERVAL",
        DatabaseType.Guid => "UUID",
        _ => type.ToString().ToUpperInvariant(),
    };
}
