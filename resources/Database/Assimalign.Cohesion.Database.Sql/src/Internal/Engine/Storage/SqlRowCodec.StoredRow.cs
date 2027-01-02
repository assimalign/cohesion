using System;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Unicode;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static partial class SqlRowCodec
{
    // One directory per open scan. Move the frontier only on demand: a predicate on
    // the first field can discard the row without even walking the second one.
    [DebuggerDisplay("Stored row through ordinal {_next}")]
    [DebuggerTypeProxy(typeof(DebugView))]
    internal struct StoredRow : IDisposable
    {
        [DebuggerDisplay("Column {Column.Name,nq}, offset {Offset}, length {Length}")]
        [DebuggerTypeProxy(typeof(DebugView))]
        private struct Cell
        {
            internal SqlCatalogColumn Column;
            internal object? Value;
            internal int Skip;
            internal int Next;
            internal int Offset;
            internal int Length;
            internal bool FromKey;
            internal bool Descending;

            private sealed class DebugView
            {
                public DebugView(Cell cell) { _ = cell; }
            }
        }

        private readonly SqlPlanExecutor _executor;
        private readonly SqlBoundTable _definition;
        private readonly Cell[] _cells;
        private readonly SqlIndexColumns? _layout;
        private readonly Collation _collation;
        private readonly byte[]? _descending;
        private ReadOnlyMemory<byte> _payload;
        private ReadOnlyMemory<byte> _key;
        private int _next;
        private readonly int _first;
        private int _offset;
        private int _fixedKeyLength;
        private byte[]? _unescaped;

        internal StoredRow(SqlPlanExecutor executor, SqlBoundTable definition, SqlReadColumns reads,
            SqlIndexColumns? layout, Collation collation)
        {
            _executor = executor;
            _definition = definition;
            _layout = layout;
            _collation = collation;
            var table = definition.Table;
            int count = layout is null ? reads.End : table.Columns.Count;
            _cells = ArrayPool<Cell>.Shared.Rent(count);
            // Link just the requested ordinals. Each skip includes any dropped
            // positions between this component and the previous requested one.
            int previous = -1, physical = 0;
            for (int i = 0; i < count; i++)
            {
                ref var cell = ref _cells[i];
                cell = new Cell { Column = table.Columns[i], FromKey = layout?.FromKey(i) == true };
                if (!reads.Contains(i)) { continue; }
                if (previous < 0) { _first = i; }
                else { _cells[previous].Next = i; }
                previous = i;
                int current = table.GetPhysicalOrdinal(i);
                cell.Skip = current - physical;
                cell.Next = count;
                physical = current + 1;
            }
            if (layout is null) { return; }
            for (int i = 0; i < layout.Keys.Length; i++)
            {
                int ordinal = layout.Keys[i];
                if (((int)layout.Index.KeyOrders[i] & 2) != 0)
                {
                    if (ordinal >= 0) { _cells[ordinal].Descending = true; }
                    _descending ??= ArrayPool<byte>.Shared.Rent(BTreeIndex.MaxKeyLength);
                }
                if (_fixedKeyLength < 0 || _descending is not null || ordinal < 0 ||
                    !_cells[ordinal].FromKey || _cells[ordinal].Column.Enum is not null ||
                    FixedColumnWidth(_cells[ordinal].Column.Type.Type) is not (> 1 and var width))
                { _fixedKeyLength = -1; continue; }
                _cells[ordinal].Offset = _fixedKeyLength;
                _cells[ordinal].Length = width;
                _fixedKeyLength += width;
            }
        }

        public void Dispose()
        {
            ArrayPool<Cell>.Shared.Return(_cells, clearArray: true);
            if (_unescaped is not null) { ArrayPool<byte>.Shared.Return(_unescaped); }
            if (_descending is not null) { ArrayPool<byte>.Shared.Return(_descending); }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Begin(ReadOnlyMemory<byte> payload, int start = 0)
        {
            _payload = payload;
            _next = _first;
            _offset = start;
        }

        internal void BeginClustered(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> payload)
        {
            Begin(payload);
            _key = key;
            var bytes = key.Span;
            if (bytes.Length > BTreeIndex.MaxKeyLength)
            { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
            var layout = _layout!;
            // Fixed ascending components can retain their slices. Check every
            // boundary, even when the full key has exactly the expected length.
            if (_fixedKeyLength == bytes.Length)
            {
                foreach (int ordinal in layout.Keys)
                {
                    ref var cell = ref _cells[ordinal];
                    if (bytes[cell.Offset] != (byte)cell.Column.Type.Type)
                    { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
                }
                return;
            }
            _fixedKeyLength = -1;
            bool reversed = false;
            int offset = 0;
            for (int i = 0; i < layout.Keys.Length; i++)
            {
                int ordinal = layout.Keys[i];
                int order = (int)layout.Index.KeyOrders[i];
                if (offset >= bytes.Length) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
                if (ordinal >= 0) { _cells[ordinal].Value = null; }
                if (bytes[offset] == ((order & 1) == 0 ? (byte)0 : (byte)255))
                {
                    if (ordinal >= 0) { _cells[ordinal].Length = 0; }
                    offset++;
                    continue;
                }

                if ((order & 2) != 0 && !reversed)
                {
                    reversed = true;
                    // Complement once, keeping the cursor's retained slices untouched.
                    for (int j = offset; j < bytes.Length; j++) { _descending![j] = (byte)~bytes[j]; }
                }
                var part = (order & 2) == 0 ? bytes[offset..] : _descending.AsSpan(offset, bytes.Length - offset);
                if (ordinal >= 0)
                {
                    SqlIndexKeyEncoding.CheckComponent(part, _cells[ordinal].Column, _collation);
                }
                int length = Width(part);
                if (ordinal >= 0 && _cells[ordinal].FromKey)
                {
                    _cells[ordinal].Offset = offset;
                    _cells[ordinal].Length = length;
                }
                offset += length;
            }
            if (offset != bytes.Length) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
        }

        // Always use the actual tag. An inserted NULL or a dropped column can
        // move every subsequent component, even if the row length is unchanged.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Width(ReadOnlySpan<byte> part)
        {
            int width = _widths[part[0]];
            if (width != 0 && width <= part.Length) { return width; }
            return VariableWidth(part);
        }

        private static readonly byte[] _widths = CreateWidths();

        private static byte[] CreateWidths()
        {
            var result = new byte[256];
            for (int i = 0; i < result.Length; i++) { result[i] = (byte)FixedColumnWidth((DatabaseType)i); }
            return result;
        }

        private static int VariableWidth(ReadOnlySpan<byte> part)
        {
            if ((DatabaseType)part[0] is DatabaseType.String or DatabaseType.Binary)
            {
                int start = part[0] == (byte)DatabaseType.String ? 2 : 1;
                if (part.Length >= start + 2 && (start == 1 || part[1] == Collation.Binary.Id))
                {
                    int end = part[start..].IndexOf((byte)0);
                    if ((uint)end < (uint)(part.Length - start - 1) && part[start + end + 1] == 0 &&
                        (start == 1 || Utf8.IsValid(part.Slice(start, end))))
                    { return start + end + 2; }
                }
            }
            return ComponentLength(part);
        }

        private void Locate(int ordinal)
        {
            var bytes = _payload.Span;
            int position = _offset;
            int next = _next;
            do
            {
                ref var cell = ref _cells[next];
                for (int skip = cell.Skip; skip > 0 && position < bytes.Length; skip--)
                { position += Width(bytes[position..]); }
                int length = 0;
                if (position < bytes.Length)
                {
                    var part = bytes[position..];
                    // A requested row decimal carries a coefficient length. The
                    // typed read validates it, so avoid a second decimal walk.
                    // Skipped components still receive the full skip checks.
                    length = next == ordinal && part[0] == (byte)DatabaseType.Decimal &&
                        part.Length >= 3 && part[1] > 2 && 3 + part[2] <= part.Length
                        ? 3 + part[2] : Width(part);
                }
                if (!cell.FromKey)
                {
                    cell.Value = null;
                    cell.Offset = position;
                    cell.Length = length == 0 ? -1 : length == 1 ? 0 : length;
                }
                else if (length > 1)
                {
                    // DecodeColumns checks the placeholder before the key supplies
                    // the final value. Preserve its error on a damaged payload.
                    var reader = new DatabaseKeyReader(bytes.Slice(position, length));
                    _ = ReadStored(ref reader, _definition.Table, cell.Column, _executor);
                }
                position += length;
                next = cell.Next;
            } while (next <= ordinal);
            _next = next;
            _offset = position;
        }

        // Zero length denotes NULL. A missing physical tail has no component
        // and takes the bound definition's frozen value, including a frozen NULL.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<byte> Component(int ordinal)
        {
            ref var cell = ref _cells[ordinal];
            if (ordinal >= _next) { Locate(ordinal); }
            if (cell.Length <= 0) { return default; }
            if (!cell.FromKey) { return _payload.Span.Slice(cell.Offset, cell.Length); }
            return cell.Descending ? _descending.AsSpan(cell.Offset, cell.Length)
                : _key.Span.Slice(cell.Offset, cell.Length);
        }

        private object? Missing(int ordinal)
            => _cells[ordinal].Value ??= _definition.MissingValues[ordinal] is { } value
                ? SqlPlanExecutor.DefaultValue(value) : null;

        internal bool IsNull(int ordinal)
        {
            var part = Component(ordinal);
            ref var cell = ref _cells[ordinal];
            if (part.IsEmpty) { return cell.Length == 0 || Missing(ordinal) is null; }
            if (part[0] == (byte)cell.Column.Type.Type && cell.Column.Enum is null &&
                (DatabaseType)part[0] is DatabaseType.Boolean or DatabaseType.Int8 or DatabaseType.Int16
                or DatabaseType.Int32 or DatabaseType.Int64 or DatabaseType.Float32 or DatabaseType.Float64
                or DatabaseType.Binary or DatabaseType.Guid or DatabaseType.TimeSpan)
            { return false; }
            if (TryBytes(ordinal, out _)) { return false; }
            // COUNT of a pointer validates it without reading the value.
            if (part[0] == (byte)DatabaseType.String && !cell.FromKey)
            {
                var reader = new DatabaseKeyReader(part);
                return (cell.Value ??= ReadStored(ref reader, _definition.Table, cell.Column, _executor)) is null;
            }
            return Read(ordinal).IsNull;
        }

        internal bool TryBytes(int ordinal, out ReadOnlySpan<byte> result)
        {
            var part = Component(ordinal);
            var column = _cells[ordinal].Column;
            if (!part.IsEmpty && column.Enum is null && (part[0] == (byte)column.Type.Type ||
                column.Type.Type == DatabaseType.Character && part[0] == (byte)DatabaseType.String))
            {
                int start = (DatabaseType)part[0] switch
                {
                    DatabaseType.String when part[1] == Collation.Binary.Id => 2,
                    DatabaseType.Binary => 1,
                    _ => 0,
                };
                if (start != 0)
                {
                    result = part[start..^2];
                    if (result.Contains((byte)0)) { result = Unescape(result); }
                    return true;
                }
            }
            result = default;
            return false;
        }

        // ComponentLength has checked every 00 FF escape. Callers compare
        // the returned bytes before asking for another value.
        private ReadOnlySpan<byte> Unescape(ReadOnlySpan<byte> source)
        {
            if (_unescaped is null || _unescaped.Length < source.Length)
            {
                if (_unescaped is not null) { ArrayPool<byte>.Shared.Return(_unescaped); }
                _unescaped = ArrayPool<byte>.Shared.Rent(source.Length);
            }
            int length = 0;
            for (int i = 0; i < source.Length; i++)
            {
                _unescaped[length++] = source[i];
                if (source[i] == 0) { i++; }
            }
            return _unescaped.AsSpan(0, length);
        }

        internal int? ReadInt32(int ordinal)
        {
            var part = Component(ordinal);
            if (part.IsEmpty) { return _cells[ordinal].Length == 0 ? null : (int?)Missing(ordinal); }
            var reader = new DatabaseKeyReader(part);
            return reader.ReadInt32();
        }

        internal bool TryReadDecimal(int ordinal, out decimal value)
        {
            var part = Component(ordinal);
            ref var cell = ref _cells[ordinal];
            if (part.IsEmpty)
            {
                if (cell.Length < 0 && Missing(ordinal) is decimal number)
                { value = number; return true; }
                value = default;
                return false;
            }
            var reader = new DatabaseKeyReader(part);
            value = DecimalValue(ref reader, in cell);
            return true;
        }

        private static decimal DecimalValue(ref DatabaseKeyReader reader, in Cell cell)
        {
            decimal number = reader.ReadDecimal();
            return cell.FromKey && cell.Column.Type.Scale is { } scale
                ? SqlCastConverter.AtScale(number, scale) : number;
        }

        internal SqlValue Read(int ordinal)
        {
            var part = Component(ordinal);
            ref var cell = ref _cells[ordinal];
            if (part.IsEmpty) { return cell.Length == 0 ? default : SqlValue.FromObject(Missing(ordinal)); }
            var reader = new DatabaseKeyReader(part);
            var column = cell.Column;
            switch (column.Type.Type)
            {
                case DatabaseType.Boolean: return SqlValue.FromBoolean(reader.ReadBoolean());
                case DatabaseType.Int8: return SqlValue.FromSByte(reader.ReadInt8());
                case DatabaseType.Int16: return SqlValue.FromInt16(reader.ReadInt16());
                case DatabaseType.Int32: return SqlValue.FromInt32(reader.ReadInt32());
                case DatabaseType.Int64: return SqlValue.FromInt64(reader.ReadInt64());
                case DatabaseType.Float32: return SqlValue.FromSingle(reader.ReadFloat32());
                case DatabaseType.Float64: return SqlValue.FromDouble(reader.ReadFloat64());
                case DatabaseType.Decimal: return SqlValue.FromDecimal(DecimalValue(ref reader, in cell));
                case DatabaseType.Date: return SqlValue.FromDate(reader.ReadDate());
                case DatabaseType.Time: return SqlValue.FromTime(reader.ReadTime());
                case DatabaseType.DateTime: return SqlValue.FromDateTime(reader.ReadDateTime());
                case DatabaseType.DateTimeOffset: return SqlValue.FromDateTimeOffset(reader.ReadDateTimeOffset());
                case DatabaseType.TimeSpan: return SqlValue.FromTimeSpan(reader.ReadTimeSpan());
                case DatabaseType.Guid: return SqlValue.FromGuid(reader.ReadGuid());
            }
            // Keep one reference for repeated uses in this row. Memory admission
            // for wide group keys and extrema counts distinct references.
            cell.Value ??= ReadReference(ref reader, column, cell.FromKey);
            return SqlValue.FromObject(SqlLargeValue.Read(cell.Value));
        }

        private object? ReadReference(ref DatabaseKeyReader reader, SqlCatalogColumn column, bool fromKey)
        {
            if (fromKey)
            {
                if (column.Enum is { } type) { return type.ReadKey(reader.ReadBinary()); }
                if (column.Type.Type == DatabaseType.Character)
                { return SqlCastConverter.ApplyModifiers(reader.ReadString(out _), column.Type); }
                return ReadColumn(ref reader, column);
            }
            return ReadStored(ref reader, _definition.Table, column, _executor);
        }

        private sealed class DebugView
        {
            public DebugView(StoredRow value) { _ = value; }
        }
    }
}
