using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed partial class DatabaseWorkspace
{
    private async ValueTask<IReadOnlyList<ToolNode>> GetSqlChildrenAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await _catalog.GetSqlAsync(cancellationToken).ConfigureAwait(false);
        var children = new List<ToolNode>();
        foreach (SqlSchemaMetadata schema in catalog.Schemas)
        {
            ToolNodeId id = $"{_database.Id}/schema/{Uri.EscapeDataString(schema.Name)}";
            ToolNodeId tables = $"{id}/tables";
            ToolNodeId views = $"{id}/views";
            ToolNodeId sequences = $"{id}/sequences";
            _catalogChildren[id] =
            [
                CatalogFolder(tables, "Tables", "tables", [.. schema.Tables.Select(table =>
                    SqlRelation(tables, table.Name, "table", _tables, WithOwner([], table.Ownership)))]),
                CatalogFolder(views, "Views", "views", [.. schema.Views.Select(view =>
                    SqlRelation(views, view.Name, "view", _views, WithOwner(Properties(
                        ("Definition", view.Definition), ("Check option", view.CheckOption), ("Updatable", YesNo(view.Updatable))),
                        view.Ownership)))]),
                CatalogFolder(sequences, "Sequences", "sequences", [.. schema.Sequences.Select(sequence =>
                    new ToolNode($"{sequences}/{Uri.EscapeDataString(sequence.Name)}", sequence.Name, "sequence", false,
                        "sequence", [], sequence.DataType.ToLowerInvariant(), Properties(("Data type", sequence.DataType),
                            ("Precision", Number(sequence.Precision)), ("Start", sequence.Start), ("Increment", sequence.Increment),
                            ("Minimum", sequence.Minimum), ("Maximum", sequence.Maximum), ("Cycle", YesNo(sequence.Cycle)))))]),
            ];
            children.Add(new ToolNode(id, schema.Name, "folder", true, "schema", []));
        }

        if (catalog.Functions.Count > 0)
        {
            children.Add(SqlFunctionsFolder($"{_database.Id}/functions", "Functions", catalog.Functions));
        }

        if (catalog.Types.Count > 0)
        {
            children.Add(SqlTypesFolder($"{_database.Id}/types", "Types", catalog.Types));
        }

        ToolNodeId domains = $"{_database.Id}/domains";
        if (catalog.Domains.Count > 0)
        {
            children.Add(CatalogFolder(domains, "Domains", "domains", [.. catalog.Domains.Select(domain =>
                new ToolNode($"{domains}/{Uri.EscapeDataString(domain.Name)}", domain.Name, "type", false,
                    "domain", [], Properties: WithOwner(Properties(("Base type", domain.BaseType)), domain.Ownership)))]));
        }

        return children;
    }

    private async ValueTask<IReadOnlyList<ToolNode>> GetSqlSystemChildrenAsync(ToolNodeId folder, CancellationToken cancellationToken)
    {
        var views = _catalog.LoadSystemTypes();
        var connection = await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
        var builtIns = await SqlCatalogReader.ReadBuiltInsAsync(connection, cancellationToken).ConfigureAwait(false);

        return
        [
            SchemaFolder(SqlCatalogReader.InformationSchema),
            SchemaFolder(SqlCatalogReader.CohesionSchema),
            SqlFunctionsFolder($"{folder}/functions", "Built-in functions", builtIns.Functions),
            SqlTypesFolder($"{folder}/types", "Built-in types", builtIns.Types),
        ];

        ToolNode SchemaFolder(string schema)
        {
            ToolNodeId id = $"{folder}/{schema}";
            return CatalogFolder(id, schema, "schema", [.. views[schema].Select(name => SqlRelation(id,
                new SqlObjectName(schema, name), "view", _views, Properties(("Schema", schema), ("Updatable", "No")),
                PreviewMode.QueryAndResults))]);
        }
    }

    private ToolNode SqlFunctionsFolder(ToolNodeId id, string label, IReadOnlyList<SqlFunctionMetadata> functions)
        => CatalogFolder(id, label, "functions", [.. functions.Select(function =>
        {
            var summary = function is { ParameterTypes: { } parameters, ReturnType: { } returnType }
                ? $"{function.Name}({DisplayTypes(parameters)}) -> {DisplayTypes(returnType)}" : null;
            return new ToolNode($"{id}/{Uri.EscapeDataString(function.Name)}/{Uri.EscapeDataString(function.ParameterTypes ?? function.Kind)}",
                function.Name, "function", false, "function", [], summary, Properties(
                    ("Kind", function.Kind), ("Parameter types", function.ParameterTypes), ("Return type", function.ReturnType),
                    ("Volatility", function.Volatility), ("Null behavior", function.NullBehavior)));
        })]);

    private ToolNode SqlTypesFolder(ToolNodeId id, string label, IReadOnlyList<SqlTypeMetadata> types)
        => CatalogFolder(id, label, "types", [.. types.Select(type =>
        {
            string? summary = type.Aliases;
            string? labels = null;
            if (type.Labels is { } values)
            {
                summary = values.Count == 1 ? "enum (1 label)" : $"enum ({Number(values.Count)} labels)";
                labels = string.Join(", ", values.Select(value => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'"));
            }
            return new ToolNode($"{id}/{Uri.EscapeDataString(type.Name)}", type.Name, "type", false, "type", [], summary,
                WithOwner(Properties(("Base type", type.BaseType), ("Aliases", type.Aliases), ("Labels", labels)), type.Ownership));
        })]);

    private static string DisplayTypes(string types) => types.Contains('"') ? types : types.ToLowerInvariant();

    private ToolNode SqlRelation(ToolNodeId folder, SqlObjectName name, string kind,
        Dictionary<ToolNodeId, SqlObjectName> relations, IReadOnlyList<ToolProperty>? properties,
        PreviewMode preview = PreviewMode.Results)
    {
        ToolNodeId id = $"{folder}/{Uri.EscapeDataString(name.Name)}";
        var action = new ToolAction("database.query.select", "Select first 100 rows", kind, true);
        relations.Add(id, name);
        _previews[id] = new(action.Id, $"SELECT * FROM {name.QuotedName} LIMIT 100;", preview);
        return new ToolNode(id, name.Name, kind, true, kind, [action], Properties: properties);
    }

    private async ValueTask<IReadOnlyList<ToolNode>> GetTableChildrenAsync(ToolNodeId node, SqlObjectName name,
        CancellationToken cancellationToken = default)
    {
        var table = await _catalog.GetTableAsync(name, cancellationToken).ConfigureAwait(false);
        ToolNodeId keys = $"{node}/keys";
        ToolNodeId indexes = $"{node}/indexes";
        ToolNodeId checks = $"{node}/constraints";
        return
        [
            ColumnFolder(node, table.Columns, table.Keys),
            CatalogFolder(keys, "Keys", "keys", [.. table.Keys.Select(key => KeyNode(keys, key))]),
            CatalogFolder(indexes, "Indexes", "indexes", [.. table.Indexes.Select(index => IndexNode(indexes, index))]),
            CatalogFolder(checks, "Constraints", "constraints", [.. table.Checks.Select(check =>
                new ToolNode($"{checks}/{Uri.EscapeDataString(check.Name)}", check.Name, "constraint", false,
                    "constraint", [], check.Clause, Properties(("Clause", check.Clause), ("Deferrable", YesNo(check.Deferrable)),
                        ("Initially deferred", YesNo(check.InitiallyDeferred)))))]),
        ];
    }

    private ToolNode ColumnFolder(ToolNodeId parent, IReadOnlyList<SqlColumnMetadata> columns, IReadOnlyList<SqlKeyMetadata> keys)
    {
        ToolNodeId id = $"{parent}/columns";
        var keysByColumn = keys.SelectMany(key => key.Columns.Select(column => (Column: column, Key: key)))
            .ToLookup(entry => entry.Column, entry => entry.Key, StringComparer.OrdinalIgnoreCase);
        return CatalogFolder(id, "Columns", "columns", [.. columns.Select(column => ColumnNode(id, column, keysByColumn[column.Name]))]);
    }

    internal static (string DataType, long? Length, long? Precision, long? Scale, long? DatetimePrecision, string Summary)
        DescribeColumn(SqlColumnMetadata column)
    {
        string dataType = column.DataType switch
        {
            "ARRAY" when column.ElementType is { } element => $"{element}[]",
            "CHARACTER VARYING" => "varchar",
            "CHARACTER" => "char",
            "BINARY VARYING" => "varbinary",
            _ => column.DataType.ToLowerInvariant(),
        };
        long? length = dataType is "char" or "varchar" or "varbinary" ? column.Length : null;
        bool exactNumeric = dataType is "numeric" or "decimal";
        long? precision = exactNumeric ? column.Precision : null;
        long? scale = exactNumeric ? column.Scale : null;
        long? datetimePrecision = dataType is "time" or "timestamp" or "timestamp with time zone" ? column.DateTimePrecision : null;
        string summary = dataType;
        if (length is > 0)
        {
            summary += $"({Number(length)})";
        }
        else if (precision.HasValue && scale.HasValue)
        {
            summary += $"({Number(precision)},{Number(scale)})";
        }

        summary += column.Identity is not null ? ", identity" : column.Nullable == false ? ", not null" : "";
        return (dataType, length, precision, scale, datetimePrecision, summary);
    }

    private static ToolNode ColumnNode(ToolNodeId folder, SqlColumnMetadata column, IEnumerable<SqlKeyMetadata> keys)
    {
        var (dataType, length, precision, scale, datetimePrecision, summary) = DescribeColumn(column);
        var identity = column.Identity;
        var properties = new List<ToolProperty>(Properties(
            ("Position", Number(column.Position)), ("Data type", dataType), ("Length", Number(length)),
            ("Precision", Number(precision)), ("Scale", Number(scale)), ("Datetime precision", Number(datetimePrecision)),
            ("Nullable", column.Nullable is bool nullable ? YesNo(nullable) : "Unknown"),
            ("Default", column.Default ?? "None"), ("Identity", YesNo(identity is not null)),
            ("Identity generation", identity?.Generation), ("Identity start", identity?.Start), ("Identity increment", identity?.Increment),
            ("Identity minimum", identity?.Minimum), ("Identity maximum", identity?.Maximum),
            ("Identity cycle", identity?.Cycle is bool cycle ? YesNo(cycle) : null)));
        var membership = keys.ToLookup(key => key.Kind, key => key.Name);
        foreach (var (kind, label) in new[] { ("PRIMARY KEY", "Primary key"), ("UNIQUE", "Unique key"), ("FOREIGN KEY", "Foreign key") })
        {
            if (membership.Contains(kind))
            {
                properties.Add(new ToolProperty(label, string.Join(", ", membership[kind])));
            }
        }

        return new ToolNode($"{folder}/{Uri.EscapeDataString(column.Name)}", column.Name,
            membership.Contains("PRIMARY KEY") ? "column.key" : "column", false, "column", [], summary, properties);
    }

    private static ToolNode KeyNode(ToolNodeId folder, SqlKeyMetadata key)
    {
        string icon = key.Kind switch
        {
            "PRIMARY KEY" => "key.primary",
            "FOREIGN KEY" => "key.foreign",
            _ => "key.unique",
        };
        string columns = string.Join(", ", key.Columns);
        string summary = $"{key.Kind.ToLowerInvariant()} ({columns})";
        var reference = key.Reference;
        string? target = reference?.Table is { } table ? $"{table.Schema}.{table.Name}" : null;
        string? targetColumns = reference is { Columns.Count: > 0 } ? string.Join(", ", reference.Columns) : null;
        if (target is not null)
        {
            summary += targetColumns is null ? $" -> {target}" : $" -> {target} ({targetColumns})";
        }

        return new ToolNode($"{folder}/{Uri.EscapeDataString(key.Name)}", key.Name, icon, false, "key", [], summary,
            Properties(("Kind", key.Kind), ("Columns", columns), ("Referenced table", target), ("Referenced columns", targetColumns),
                ("Match option", reference?.MatchOption), ("Update rule", reference?.UpdateRule), ("Delete rule", reference?.DeleteRule),
                ("Deferrable", YesNo(key.Deferrable)), ("Initially deferred", YesNo(key.InitiallyDeferred))));
    }

    internal static ToolNode IndexNode(ToolNodeId folder, SqlIndexMetadata index)
    {
        string kind = DisplayIndexKind(index.Kind);
        string keys = string.Join(", ", index.Keys.Select(column => FormatIndexKey(column, includeDefaults: false)));
        string included = string.Join(", ", index.Included);
        string prefix = index.PrimaryKey ? "primary key " : index.Unique ? "unique " : "";
        string summary = index.Analyzer is { } analyzer ? $"({keys}), {kind} ({analyzer})" : $"{prefix}({keys})";
        if (index.Included.Count > 0)
        {
            summary += $" include ({included})";
        }
        if (index.Predicate is not null)
        {
            summary += $" where {index.Predicate}";
        }

        string keyOrders = index.Analyzer is not null ? keys
            : string.Join(", ", index.Keys.Select(column => FormatIndexKey(column, includeDefaults: true)));
        return new ToolNode($"{folder}/{Uri.EscapeDataString(index.Name)}", index.Name, "index", false, "index", [], summary,
            WithOwner(Properties(("Kind", kind), ("Analyzer", index.Analyzer),
                ("Key columns", keyOrders), ("Included columns", index.Included.Count > 0 ? included : null),
                ("Unique", YesNo(index.Unique)), ("Primary key", YesNo(index.PrimaryKey)), ("Predicate", index.Predicate)), index.Ownership));
    }

    private static string FormatIndexKey(SqlIndexColumn column, bool includeDefaults)
    {
        string direction = column.Direction switch
        {
            null => includeDefaults ? " asc" : "",
            "DESC" => " desc",
            _ => $" {column.Direction}",
        };
        string? placement = column.NullPlacement?.ToLowerInvariant();
        if (includeDefaults && column.Direction is null or "DESC")
        {
            placement ??= column.Direction == "DESC" ? "last" : "first";
        }
        return column.Name + direction + (placement is null ? "" : $" nulls {placement}");
    }

    private static IReadOnlyList<ToolProperty>? WithOwner(IReadOnlyList<ToolProperty> properties, SqlOwnership? ownership)
        => ownership is null ? properties.Count == 0 ? null : properties
            : [.. properties, .. Properties(("Owner", ownership.Owner), ("Owning schema", ownership.OwningSchema))];
}
