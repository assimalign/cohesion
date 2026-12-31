using System;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Names a clustered row or a record-page version. Locks, index entries and undo use the same number.
/// </summary>
internal readonly record struct SqlRowId(ulong Number) : IComparable<SqlRowId>
{
    internal static SqlRowId Stored(PageId page, int slot) => new(SqlStorage.PackLocation(page, slot));

    internal (PageId PageId, int SlotIndex) Unpack() => SqlStorage.UnpackLocation(Number);

    // Storage's allocation bitmap has one bit per page and at most Int32.MaxValue words.
    // Counting down from page -1 leaves the high bit set, outside the stored range.
    internal static SqlRowId Planned(int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        return new(SqlStorage.PackLocation(-1L - ordinal, 0));
    }

    internal bool IsStored => Number <= long.MaxValue;

    public int CompareTo(SqlRowId other) => Number.CompareTo(other.Number);

    // Each column owns one document in the row's consecutive block.
    internal ulong Document(int column, int columns) => checked(Number * (ulong)columns + (ulong)column);

    internal static bool TryReadDocument(ulong document, int column, int columns, out SqlRowId row)
    {
        if (columns == 1)
        {
            row = new(document);
            return column == 0;
        }
        var (number, position) = Math.DivRem(document, (ulong)columns);
        row = new(number);
        return position == (ulong)column;
    }

    // Signed BIGINT cells preserve both unsigned bit patterns in a frame or a temporary run.
    // A null name belongs to a null-extended side.
    internal const int FrameCells = 2;

    internal void Write(object?[] row, int ordinal, TransactionSequence writer)
    {
        row[ordinal] = unchecked((long)Number);
        row[ordinal + 1] = unchecked((long)writer.Value);
    }

    internal static (SqlRowId Row, TransactionSequence Writer) Read(object?[] row, int ordinal)
        => (new(unchecked((ulong)(long)row[ordinal]!)), new(unchecked((ulong)(long)row[ordinal + 1]!)));
}
