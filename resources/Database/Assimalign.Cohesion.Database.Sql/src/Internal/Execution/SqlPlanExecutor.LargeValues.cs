using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    /// <summary>
    /// Reads a column value that is stored outside its row.
    /// </summary>
    /// <param name="table">The table of the row.</param>
    /// <param name="column">The value's column.</param>
    /// <param name="pointer">The row's pointer.</param>
    /// <returns>The value.</returns>
    /// <exception cref="StorageCorruptionException">A chunk of the value is missing or damaged.</exception>
    /// <exception cref="SqlExecutionException">The value alone would exceed the statement's memory budget.</exception>
    internal object ReadLargeValue(SqlCatalogTable table, SqlCatalogColumn column, SqlLargeValuePointer pointer)
    {
        AdmitLargeValues(pointer.Length);
        try
        {
            if (_storage.ReadLargeValue(table.ObjectId, pointer.Location, pointer.Length, pointer.Checksum) is { } component)
            {
                var reader = new DatabaseKeyReader(component);
                if (SqlRowCodec.ReadColumn(ref reader, column) is { } value && reader.IsAtEnd) { return value; }
            }
        }
        catch (Exception defect) when (defect is DatabaseTypeException or ArgumentException or OverflowException)
        {
            throw Damaged(defect);
        }
        throw Damaged(null);

        StorageCorruptionException Damaged(Exception? defect)
        {
            var (page, slot) = SqlStorage.UnpackLocation(pointer.Location);
            return new(page, slot, string.Format(CultureInfo.CurrentCulture, ErrorMessages.LargeValueDamaged, column.Name, table.Schema, table.Name), defect);
        }
    }

    /// <summary>
    /// Admits stored values that the statement is about to hold for the row it is on.
    /// </summary>
    /// <remarks>
    /// The current row is working memory, so its values are held against the whole budget and not
    /// against what is left of it: the rest can belong to the sort or the spool that the row goes to
    /// next. What the statement keeps is charged where it is kept, as a value from the row is.
    /// </remarks>
    /// <param name="length">The values' stored bytes together.</param>
    /// <exception cref="SqlExecutionException">The values would exceed the statement's memory budget.</exception>
    internal void AdmitLargeValues(long length)
    {
        // The stored bytes, and at most twice as many for a text's UTF-16.
        if (3 * length > _definitions.StatementMemoryBudget)
        {
            throw SqlExecutionException.StatementMemoryBudget(_definitions.StatementMemoryBudget);
        }
    }

    // Takes a stored value into an output row. The row holds all of its values before anything is charged for it.
    private static object? DeliverLargeValue(SqlLargeValue value, SqlProjection projection, ref long rowLength)
    {
        if (projection.KeepsLargeValue) { return value; }
        rowLength += value.Pointer.Length;
        value.Admit(rowLength);
        return value.Deliver();
    }

    private static void AdmitLargeValues(object?[] row, IReadOnlyList<SqlProjection> projections)
    {
        long length = 0;
        for (int index = 0; index < projections.Count; index++)
        {
            if (projections[index].ColumnOrdinal is int ordinal && row[ordinal] is SqlLargeValue value && !projections[index].KeepsLargeValue)
            {
                length += value.Pointer.Length;
                value.Admit(length);
            }
        }
    }

    // RETURNING keeps its rows until the result is handed over. A value that the statement read for
    // one of them is charged here, because the rows it came from only point to it.
    private object?[] ProjectReturning(object?[] row, IReadOnlyList<SqlProjection> returning, SqlExpressionEvaluator evaluator,
        CancellationToken cancellationToken)
    {
        var output = ProjectRow(row, returning, evaluator, cancellationToken);
        if (Array.Exists(row, static value => value is SqlLargeValue))
        {
            foreach (var value in output)
            {
                if (value is not null) { _metrics?.ReserveHashMemory(SqlHashJoinTable.ValueBytes(value), _definitions.StatementMemoryBudget); }
            }
        }
        return output;
    }

    // A row that stays inside the statement passes the marker on, and the value is read where it is used.
    private static bool KeepsMarker(SqlProjection projection, object? value)
        => value is SqlLargeValue && projection.KeepsLargeValue;

    // How many bytes of large values the rows of one physical bracket may carry together: no more
    // than its ordinary records, and a small share of a small budget.
    private long LargeBatchBytes => Math.Min(64L * SlottedPage.MaxRecordSize, _definitions.StatementMemoryBudget / 16);

    private static long LargeValueBytes(object?[] values)
    {
        long bytes = 0;
        foreach (var value in values) { if (value is SqlLargeValue large) { bytes += large.Pointer.Length; } }
        return bytes;
    }

    private byte[] ReserveVersion(SqlCatalogTable table, object?[] values, SqlStatementContext statement,
        SqlInsertBatch? batch = null, bool isUpdate = false)
    {
        var image = EncodeVersion(table, values, statement);
        return ReserveStagedRow(statement, image, batch, isUpdate, table.ClusteredIndex is not null && SqlRowVersions.IsStaged(image));
    }

    // An encoded row that moves values is as large as they are, and nothing else bounds it.
    // The statement's own memory object takes the charge when it has one, so that an attempt
    // that starts over gives it back. A batch has charged the values of the rows it inserts, not
    // those an update of ON CONFLICT computed.
    private byte[] ReserveStagedRow(SqlStatementContext statement, byte[] image, SqlInsertBatch? batch = null, bool isUpdate = false, bool staged = false)
    {
        if (!staged && image.Length <= SlottedPage.MaxRecordSize) { return image; }
        long budget = _definitions.StatementMemoryBudget;
        if (batch is not null) { batch.ReserveStaged(isUpdate ? StagedRowBytes(image) : image.Length); }
        else if (statement.Metrics.DmlMemory(budget) is { } memory) { memory.Reserve(StagedRowBytes(image)); }
        else { statement.Metrics.ReserveHashMemory(StagedRowBytes(image), budget); }
        return image;
    }

    // Zero for a row that is stored as it is.
    private static long LargeImageBytes(SqlCatalogTable table, byte[] image)
        => (table.ClusteredIndex is null ? image.Length > SlottedPage.MaxRecordSize : SqlRowVersions.IsStaged(image)) ? image.Length : 0;

    private void ReleaseStagedRow(SqlStatementContext statement, SqlCatalogTable table, byte[] image)
    {
        if (LargeImageBytes(table, image) == 0) { return; }
        if (statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget) is { } memory) { memory.Release(StagedRowBytes(image)); }
        else { statement.Metrics.ReleaseHashMemory(StagedRowBytes(image)); }
    }

    // The encoded row and the values it was encoded from. A read of the values charges as much,
    // so a value that a statement can store is one that a statement can read.
    private static long StagedRowBytes(byte[] image) => 3L * image.Length;
}
