using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Stands in a decoded row for a column value that is stored outside the row. The row is read without
/// the value's pages. The code that uses the value reads it (<see cref="Read(object?)"/>).
/// </summary>
/// <remarks>
/// <para>
/// The marker stays in the row it was decoded into and never takes the value in, so a row that a
/// join, a sort or a write keeps has one small size for its whole life, and the value's memory
/// belongs to whoever uses it. PostgreSQL passes toasted datums through its executor the same way
/// (<c>src/backend/access/common/detoast.c</c>).
/// </para>
/// <para>
/// The last value read is remembered weakly, so two uses in one expression usually read it once and
/// a kept row does not keep it alive.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlLargeValue ({_column.Name,nq}, {Pointer.Length} bytes)")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlLargeValue
{
    /// <summary>
    /// The bytes a kept row is charged for the marker, its weak reference included.
    /// </summary>
    internal const long RetainedBytes = 96;

    private readonly SqlPlanExecutor? _executor;
    private readonly SqlCatalogTable _table;
    private readonly SqlCatalogColumn _column;
    private WeakReference<object>? _value;

    internal SqlLargeValue(SqlPlanExecutor? executor, SqlCatalogTable table, SqlCatalogColumn column, SqlLargeValuePointer pointer)
    {
        _executor = executor;
        _table = table;
        _column = column;
        Pointer = pointer;
    }

    /// <summary>
    /// Gets the row's pointer to the value.
    /// </summary>
    internal SqlLargeValuePointer Pointer { get; }

    /// <summary>
    /// Tells whether the value belongs to the pages of a table definition, so that a new version of
    /// the row can keep the pointer. A rewritten table has a new object id and stores its values again.
    /// </summary>
    internal bool IsStoredFor(SqlCatalogTable table) => _table.ObjectId == table.ObjectId;

    /// <summary>
    /// Tells whether another marker stands for a value of the same column.
    /// </summary>
    internal bool IsSameColumn(SqlLargeValue other) => ReferenceEquals(_table, other._table) && ReferenceEquals(_column, other._column);

    /// <summary>
    /// Gets the marker for another value of the same column.
    /// </summary>
    internal SqlLargeValue WithPointer(SqlLargeValuePointer pointer) => new(_executor, _table, _column, pointer);

    /// <summary>
    /// Admits the values an output row holds together, this one included.
    /// </summary>
    /// <param name="length">The values' stored bytes.</param>
    /// <exception cref="SqlExecutionException">The values would exceed the statement's memory budget.</exception>
    internal void Admit(long length) => _executor!.AdmitLargeValues(length);

    /// <summary>
    /// Gets a row value for use: the stored value for a marker, any other value as it is.
    /// </summary>
    /// <param name="value">A value taken from a decoded row.</param>
    /// <returns>The value.</returns>
    /// <exception cref="Assimalign.Cohesion.Database.Storage.StorageCorruptionException">A chunk of the value is missing or damaged.</exception>
    /// <exception cref="SqlExecutionException">The value alone would exceed the statement's memory budget.</exception>
    internal static object? Read(object? value) => value is SqlLargeValue large ? large.ReadValue() : value;

    /// <summary>
    /// Gets the value for an output that owns it. A binary value is an array of its own, because
    /// the reader of a result may change it.
    /// </summary>
    internal object Deliver()
    {
        if (_column.Type.Type != DatabaseType.Binary) { return ReadValue(); }
        return _value is { } remembered && remembered.TryGetTarget(out var value) ? SqlBinaryValue.CopyShared(value)!
            : _executor!.ReadLargeValue(_table, _column, Pointer);
    }

    private object ReadValue()
    {
        if (_value is { } remembered && remembered.TryGetTarget(out var value)) { return value; }
        value = _executor!.ReadLargeValue(_table, _column, Pointer);
        if (_value is null) { _value = new(value); } else { _value.SetTarget(value); }
        return value;
    }

    private sealed class DebugView
    {
        public DebugView(SqlLargeValue value)
        {
            _ = value;
        }
    }
}
