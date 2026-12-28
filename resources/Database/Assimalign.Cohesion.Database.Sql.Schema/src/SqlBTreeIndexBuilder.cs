using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Declares the key order, contents and row filter of a B-tree index.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlBTreeIndexBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlBTreeIndexBuilder
{
    private readonly string _name;
    private readonly string[] _keys;
    private readonly List<(SqlIndexKeyOption Option, string Column)> _options = [];
    private int _uniqueCount;
    private int _includeCount;
    private int _whereCount;
    private string[] _included = [];
    private string? _predicate;

    internal SqlBTreeIndexBuilder(string name, string[] keys)
    {
        _name = name;
        _keys = keys;
    }

    /// <summary>
    /// Enforces uniqueness among the indexed rows.
    /// </summary>
    /// <returns>This builder.</returns>
    public SqlBTreeIndexBuilder Unique()
    {
        _uniqueCount++;
        return this;
    }

    /// <summary>
    /// Orders keys from highest to lowest.
    /// </summary>
    /// <param name="columns">The key names, or none for every key.</param>
    /// <returns>This builder.</returns>
    public SqlBTreeIndexBuilder Descending(params string[] columns) => Order(SqlIndexKeyOption.Descending, columns);

    /// <summary>
    /// Places NULL before other values.
    /// </summary>
    /// <param name="columns">The key names, or none for every key.</param>
    /// <returns>This builder.</returns>
    public SqlBTreeIndexBuilder NullsFirst(params string[] columns) => Order(SqlIndexKeyOption.NullsFirst, columns);

    /// <summary>
    /// Places NULL after other values.
    /// </summary>
    /// <param name="columns">The key names, or none for every key.</param>
    /// <returns>This builder.</returns>
    public SqlBTreeIndexBuilder NullsLast(params string[] columns) => Order(SqlIndexKeyOption.NullsLast, columns);

    /// <summary>
    /// Stores additional columns in each index entry.
    /// </summary>
    /// <param name="columns">The non-key columns to store.</param>
    /// <returns>This builder.</returns>
    public SqlBTreeIndexBuilder Include(params string[] columns)
    {
        _includeCount++;
        _included = SqlIndexBuilder.CopyNames(columns);
        return this;
    }

    /// <summary>
    /// Indexes only rows that satisfy the predicate.
    /// </summary>
    /// <param name="sql">The SQL predicate without WHERE.</param>
    /// <returns>This builder.</returns>
    public SqlBTreeIndexBuilder Where(string sql)
    {
        _whereCount++;
        _predicate = sql ?? string.Empty;
        return this;
    }

    private SqlBTreeIndexBuilder Order(SqlIndexKeyOption option, string[] columns)
    {
        foreach (string column in columns is { Length: 0 } ? _keys : columns ?? [string.Empty])
        {
            _options.Add((option, column ?? string.Empty));
        }
        return this;
    }

    internal CompiledSchemaIndex Snapshot(SqlTableId table, List<SqlSchemaValidationError> errors)
    {
        string path = $"{table.Path}.indexes.{_name}";
        if (_uniqueCount > 1) { SqlSchemaCompiler.Duplicate($"{path}.isUnique", errors); }
        if (_whereCount > 1) { SqlSchemaCompiler.Duplicate($"{path}.predicate", errors); }
        if (_includeCount > 1) { SqlSchemaCompiler.Duplicate($"{path}.includedColumns", errors); }
        if (_includeCount > 0 && _included.Length == 0)
        {
            errors.Add(new(SqlSchemaValidationErrorCode.IncompleteDeclaration, $"{path}.includedColumns", ErrorMessages.IndexIncludeEmpty));
        }

        var orders = _options.Count == 0 ? null : SqlCompiledSchemaValidator.KeyOrders(table, _name, _keys, _options, errors);
        return new CompiledSchemaIndex(_name, _keys, _uniqueCount > 0, _predicate, orders, IncludedColumns: _included);
    }

    private sealed class DebugView
    {
        public DebugView(SqlBTreeIndexBuilder value) => _ = value;
    }
}
