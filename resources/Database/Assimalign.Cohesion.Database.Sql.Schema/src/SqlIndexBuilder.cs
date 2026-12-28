using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Declares a secondary index.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlIndexBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlIndexBuilder
{
    private readonly string _name;
    private SqlBTreeIndexBuilder? _tree;
    private CompiledSchemaIndex? _text;
    private int _count;

    internal SqlIndexBuilder(string name) => _name = name;

    /// <summary>
    /// Declares a B-tree index.
    /// </summary>
    /// <param name="columns">The ordered key columns.</param>
    /// <returns>The builder for this B-tree.</returns>
    public SqlBTreeIndexBuilder BTree(params string[] columns)
    {
        _count++;
        return _tree = new SqlBTreeIndexBuilder(_name, CopyNames(columns));
    }

    /// <summary>
    /// Declares a full-text index with the English analyzer.
    /// </summary>
    /// <param name="columns">The character string columns to search.</param>
    public void FullText(params string[] columns) => FullText("english", columns);

    /// <summary>
    /// Declares a full-text index with the given analyzer.
    /// </summary>
    /// <param name="configuration">The analyzer name, english or simple.</param>
    /// <param name="columns">The character string columns to search.</param>
    public void FullText(string configuration, string[] columns)
    {
        _count++;
        _text = new CompiledSchemaIndex(_name, CopyNames(columns), Method: CompiledSchemaIndexMethod.FullText,
            FullTextConfiguration: configuration);
    }

    internal static string[] CopyNames(string[]? columns)
        => columns?.Select(name => name ?? string.Empty).ToArray() ?? [];

    internal CompiledSchemaIndex Snapshot(SqlTableId table, List<SqlSchemaValidationError> errors)
    {
        if (_count > 1) { SqlSchemaCompiler.Duplicate($"{table.Path}.indexes.{_name}.method", errors); }
        return _tree?.Snapshot(table, errors) ?? _text ?? new CompiledSchemaIndex(_name, []);
    }

    private sealed class DebugView
    {
        public DebugView(SqlIndexBuilder value) => _ = value;
    }
}
