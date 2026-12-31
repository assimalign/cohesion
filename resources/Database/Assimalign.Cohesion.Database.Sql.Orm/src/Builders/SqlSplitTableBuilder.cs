using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Declares a second table of an entity.
/// </summary>
[DebuggerDisplay("SqlSplitTableBuilder")]
[DebuggerTypeProxy(typeof(SqlSplitTableBuilder.DebugView))]
public sealed class SqlSplitTableBuilder
{
    private readonly SqlModelBuilder _model;
    private readonly string? _singleSelection;

    internal SqlSplitTableBuilder(SqlModelBuilder model, string name, IReadOnlyList<IOrmEntityMember> values, string? singleSelection)
    {
        _model = model;
        _singleSelection = singleSelection;
        Name = name;
        Values = values;
    }

    internal string Name { get; }

    internal string? Schema { get; private set; }

    internal IReadOnlyList<IOrmEntityMember> Values { get; }

    internal IReadOnlyList<string> KeyColumns { get; private set; } = [];

    /// <summary>
    /// Names the columns of the entity's key in this table, one for each stored value of the key.
    /// </summary>
    /// <param name="columns">The key column names in the order of the entity key.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException">The array or a column name is null.</exception>
    /// <exception cref="ArgumentException">No columns are given or a name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public SqlSplitTableBuilder HasKey(params string[] columns)
    {
        _model.CheckMutable();
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Length == 0)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitKeyMissing, Name), nameof(columns));
        }

        foreach (string column in columns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(column, nameof(columns));
        }

        KeyColumns = [.. columns];
        return this;
    }

    /// <summary>
    /// Selects the schema of this table. Without it, the table is in the schema of the entity's own table.
    /// </summary>
    /// <param name="schema">The name of the schema in the database.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public SqlSplitTableBuilder HasSchema(string schema)
    {
        _model.CheckMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        Schema = schema;
        return this;
    }

    internal string GetPath(IOrmEntityMember value)
        => _singleSelection is null || value.Name == _singleSelection ? value.Name : value.Name[(_singleSelection.Length + 1)..];

    private sealed class DebugView
    {
        public DebugView(SqlSplitTableBuilder builder)
        {
            _ = builder;
        }
    }
}
