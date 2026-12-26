using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Numbers the columns whose large values a statement's temporary rows point to. A temporary row
/// keeps the pointer and the number, and the value itself stays in the table until something uses it.
/// </summary>
[System.Diagnostics.DebuggerDisplay("SQL large value columns ({_columns.Count})")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlLargeValueSources
{
    // One marker for each column. A new marker for the same column is made from it.
    private readonly List<SqlLargeValue> _columns = [];

    /// <summary>
    /// Gets the number of a value's column, a new one the first time.
    /// </summary>
    internal int Add(SqlLargeValue value)
    {
        for (int index = 0; index < _columns.Count; index++)
        {
            if (_columns[index].IsSameColumn(value)) { return index; }
        }
        _columns.Add(value);
        return _columns.Count - 1;
    }

    /// <summary>
    /// Gets the marker for a pointer that a temporary row holds, or null when no column has the number.
    /// </summary>
    internal SqlLargeValue? Find(int column, SqlLargeValuePointer pointer)
        => (uint)column < (uint)_columns.Count ? _columns[column].WithPointer(pointer) : null;

    private sealed class DebugView
    {
        public DebugView(SqlLargeValueSources value)
        {
            _ = value;
        }
    }
}
