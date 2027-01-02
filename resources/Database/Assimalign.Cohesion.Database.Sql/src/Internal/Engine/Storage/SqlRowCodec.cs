using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;


namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Encodes table rows as MVCC-stamped typed records: a fixed 16-byte version
/// header — the writer and deleter <see cref="TransactionSequence"/> stamps, the
/// B+Tree leaf-entry design adopted for the record space — followed by the
/// owning table's object id and one self-describing component per physical
/// column in physical-ordinal order, up to the last live stored column.
    /// An interior virtual position contains NULL and a trailing one has no bytes.
/// The object-id prefix names the table the record belongs to: each table keeps its
/// records in its own page chain, so a decode checks the prefix rather than filtering
/// by it, and a mismatch is a damaged record (#1362); the fixed-width stamp header is what
/// makes tombstoning an in-place, same-length update (a deleter stamp never
/// relocates a record) and keeps ADD COLUMN's missing-tail decode intact
/// (stamps sit in front of the tuple, never after the columns).
/// </summary>
/// <remarks>
/// <para>
/// A dropped column keeps its physical ordinal (#1241): a version written before the
/// drop still stores its value there, and one written after stores NULL, as
/// PostgreSQL's INSERT and UPDATE store a null for a dropped attribute
/// (<c>src/backend/optimizer/prep/preptlist.c:446-455</c>, <c>expand_targetlist</c>).
/// Decoding walks every physical component and skips the dropped ones without
/// materializing them, as <c>heap_deform_tuple</c> walks a dropped attribute by its
/// stored length (<c>src/backend/access/common/heaptuple.c:1254</c>). Because a physical
/// ordinal is never reused, a version decodes onto the right columns under every
/// definition of its table that a statement able to see the version can bind: one
/// written before or after a drop or an addition, read through a definition bound
/// before or after it.
/// </para>
/// <para>
/// A version stores nothing past its last live column. A dropped ordinal at the end of
/// the layout needs no NULL: a record that ends early is read as a missing tail, and every
/// column added later takes an ordinal past the dropped ones, so it is that version's
/// missing tail too. A dropped ordinal ahead of a live column costs every version written
/// afterwards one byte, the NULL component, and lowers the largest row the table can store
/// by as much; PostgreSQL pays a null-bitmap bit for each dropped attribute in every new
/// tuple (<c>doc/src/sgml/limits.sgml:133-136</c>). The one definition that reads such a
/// version differently is one bound before a trailing drop, which reads the dropped column
/// from the missing tail rather than as a stored NULL; no statement does, because a
/// statement's snapshot is taken before it binds, and every version written after a drop
/// commits after it.
/// </para>
/// </remarks>
internal static partial class SqlRowCodec
{
    /// <summary>
    /// The SQL record-space version stored in the catalog. It covers the catalog tuples,
    /// row layouts and physical index registrations, including posting methods and spatial bounds.
    /// </summary>
    internal const int RecordSpaceFormatVersion = 57;

    // What a row that moves values is brought down to, so that four of them share a page
    // (PostgreSQL's TOAST_TUPLE_TARGET, src/include/access/heaptoast.h:34-50).
    internal const int LargeRowTarget = SlottedPage.MaxRecordSize / 4;

    // The shortest value that moves to reach the target.
    internal const int MinimumLargeValue = 1024;

    private const int maxStackColumns = 256;

    /// <summary>
    /// The size of the fixed version-stamp header preceding the tuple payload.
    /// </summary>
    internal const int StampHeaderSize = RecordVersionStamp.HeaderSize;

    /// <summary>
    /// The size of what names a record: the version stamps and the owning table's object id, a
    /// type tag and eight bytes.
    /// </summary>
    internal const int VersionPrefixSize = StampHeaderSize + 1 + sizeof(ulong);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static object?[] DecodeColumns(ref DatabaseKeyReader reader, SqlCatalogTable table,
        out int storedColumnCount, SqlPlanExecutor? executor, bool target, SqlReadColumns? reads)
    {
        storedColumnCount = 0;
        int count = table.Columns.Count;
        var values = new object?[count + (target ? SqlRowId.FrameCells : 0)];
        var dropped = table.DroppedColumnOrdinals;
        if (reads?.Count == count) { reads = null; }
        int end = reads is null ? table.PhysicalColumnCount
            : reads.End == 0 ? 0 : table.GetPhysicalOrdinal(reads.End - 1) + 1;
        int nextDrop = dropped.Count == 0 ? end : dropped[0];
        for (int physical = 0, next = 0; physical < end && !reader.IsAtEnd; physical++)
        {
            // A record that ends early was written before the columns it lacks were added.
            if (physical == nextDrop)
            {
                nextDrop = ++next < dropped.Count ? dropped[next] : end;
                reader.Skip();
                continue;
            }

            int ordinal = storedColumnCount++;
            if (reads is not null && !reads.Contains(ordinal)) { reader.Skip(); continue; }
            values[ordinal] = ReadStored(ref reader, table, table.Columns[ordinal], executor);
        }

        return values;
    }

    /// <summary>
    /// Encodes a row version under a table definition: one component per physical column up
    /// to the last stored one. Earlier dropped and virtual ordinals contain only NULL.
    /// </summary>
    /// <param name="table">The definition the version is written under.</param>
    /// <param name="values">The live columns' values, by position in <see cref="SqlCatalogTable.Columns"/>.</param>
    /// <param name="writer">The writing transaction's stamp.</param>
    /// <param name="layout">The main tree layout, or null for a record page.</param>
    /// <param name="key">The encoded clustering key, when present.</param>
    /// <returns>The stamped record, or a staged row when values are moved out of it (<see cref="SqlStagedRow"/>).</returns>
    /// <exception cref="SqlEvaluationException">The row does not fit, not even without its large values.</exception>
    internal static byte[] Encode(SqlCatalogTable table, object?[] values, TransactionSequence writer,
        SqlIndexColumns? layout = null, IndexKey key = default)
    {
        var writerCodec = new DatabaseKeyWriter();
        if (layout is null) { writerCodec.AppendInt64((long)table.ObjectId); }

        // A virtual slot has no payload. Omit the entire absent tail and
        // keep a NULL marker only when a later stored column needs its offset.
        int last = table.Columns.Count - 1;
        if (table.HasVirtualColumns)
        {
            while (last >= 0 && table.Columns[last].IsVirtual) { last--; }
        }
        int stored = last < 0 ? 0 : table.GetPhysicalOrdinal(last) + 1;
        Span<int> starts = stored < maxStackColumns ? stackalloc int[stored + 1] : new int[stored + 1];
        var dropped = table.DroppedColumnOrdinals;
        for (int physical = 0, column = 0, next = 0; physical < stored; physical++)
        {
            starts[physical] = writerCodec.Length;
            if (next < dropped.Count && dropped[next] == physical)
            {
                next++;
                writerCodec.AppendNull();
                continue;
            }

            var definition = table.Columns[column];
            if (definition.IsVirtual || layout?.FromKey(column) == true) { writerCodec.AppendNull(); }
            else if (definition.Enum is { } type && values[column] is { } value)
            {
                writerCodec.AppendInt32(type.Convert(value).Label.Id);
            }
            else if (values[column] is SqlLargeValue large && large.IsStoredFor(table))
            {
                // The new version keeps pointing to the value the old one stored.
                writerCodec.AppendString(large.Pointer.ToText(), SqlLargeValuePointer.Marker);
            }
            else { AppendValue(writerCodec, definition.Type.Type, SqlLargeValue.Read(values[column])); }
            column++;
        }

        int prefix = layout is null ? StampHeaderSize : SqlRowVersions.HeaderSize + key.Length;
        int limit = layout is null ? SlottedPage.MaxRecordSize : BTreeIndex.MaxPayloadLength(key.Length);
        if ((layout is null ? StampHeaderSize : 0) + writerCodec.Length > limit)
        {
            starts[stored] = writerCodec.Length;
            Span<byte> header = stackalloc byte[prefix];
            header.Clear();
            if (layout is null) { RecordVersionStamp.WriteWriter(header, writer); }
            else { SqlRowVersions.WriteKey(header, key, staged: true); }
            return MoveLargeValues(table, values, header, writerCodec.WrittenSpan, starts, limit, layout);
        }
        if (layout is null)
        {
            byte[] payload = writerCodec.ToArray();
            var record = new byte[StampHeaderSize + payload.Length];
            RecordVersionStamp.WriteWriter(record, writer);
            payload.CopyTo(record.AsSpan(StampHeaderSize));
            return record;
        }
        var image = new byte[prefix + writerCodec.Length];
        SqlRowVersions.WriteKey(image, key, staged: false);
        writerCodec.WrittenSpan.CopyTo(image.AsSpan(prefix));
        return image;
    }

    // The row does not fit. Move its largest values out, as PostgreSQL's toaster does
    // (src/backend/access/heap/heaptoast.c:156-233), until the row that is left takes a quarter
    // of a page. A value shorter than one kilobyte moves only when the row would not fit otherwise.
    private static byte[] MoveLargeValues(SqlCatalogTable table, object?[] values, ReadOnlySpan<byte> header,
        ReadOnlySpan<byte> payload, ReadOnlySpan<int> starts, int limit, SqlIndexColumns? layout)
    {
        var moved = new bool[starts.Length - 1];
        var candidates = new List<(int Length, int Physical)>();
        for (int column = 0; column < values.Length; column++)
        {
            var definition = table.Columns[column];
            if (values[column] is null || definition.IsVirtual || !IsMovable(definition) ||
                layout is not null && Array.IndexOf(layout.Keys, column) >= 0) { continue; }
            int physical = table.GetPhysicalOrdinal(column);
            int length = starts[physical + 1] - starts[physical];
            if (length > SqlLargeValuePointer.Size) { candidates.Add((length, physical)); }
        }
        candidates.Sort(static (left, right) => left.Length != right.Length ? right.Length.CompareTo(left.Length) : left.Physical.CompareTo(right.Physical));

        long size = (layout is null ? (long)StampHeaderSize : 0) + payload.Length;
        int movedLength = 0;
        int count = 0;
        foreach (var (length, physical) in candidates)
        {
            if (size <= (length < MinimumLargeValue ? limit : LargeRowTarget)) { break; }
            moved[physical] = true;
            size -= length - SqlLargeValuePointer.Size;
            movedLength += length;
            count++;
        }
        if (size > limit)
        {
            // PostgreSQL heap/hio.c:527-534 rejects an oversized tuple before heap mutation.
            throw SqlEvaluationException.RowTooLarge($"{table.Schema}.{table.Name}", (int)size, limit);
        }

        int recordLength = (int)size + (layout is null ? 0 : header.Length);
        return SqlStagedRow.Create(header, payload, starts, moved, recordLength, movedLength, count);
    }

    // A label is stored as its number and every other type here has a fixed or short component.
    private static bool IsMovable(SqlCatalogColumn column) => column.Enum is null && column.Type.Type is
        DatabaseType.String or DatabaseType.Character or DatabaseType.Json or DatabaseType.JsonBinary or
        DatabaseType.Binary or DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography;

    /// <summary>
    /// Lists the pointers of a stored row, those at dropped ordinals included.
    /// </summary>
    /// <param name="record">The stored record.</param>
    /// <returns>The pointers, or null when every value is in the row.</returns>
    /// <exception cref="DatabaseTypeException">The record is malformed.</exception>
    internal static List<SqlLargeValuePointer>? ReadPointers(ReadOnlySpan<byte> record)
        => ReadPayloadPointers(record[StampHeaderSize..]);

    internal static List<SqlLargeValuePointer>? ReadPayloadPointers(ReadOnlySpan<byte> payload)
    {
        // Most rows have no pointer, and their texts need no decoding to tell.
        if (payload.IndexOf([(byte)DatabaseType.String, SqlLargeValuePointer.Marker.Id]) < 0) { return null; }
        List<SqlLargeValuePointer>? pointers = null;
        var reader = new DatabaseKeyReader(payload);
        while (!reader.IsAtEnd)
        {
            if (reader.PeekType() != DatabaseType.String) { reader.Skip(); continue; }
            string text = reader.ReadString(out var collation);
            if (collation.Id == SqlLargeValuePointer.Marker.Id && SqlLargeValuePointer.TryParse(text, out var pointer))
            { (pointers ??= []).Add(pointer); }
        }
        return pointers;
    }

    /// <summary>
    /// Reads the version stamps from a stamped record.
    /// </summary>
    internal static (TransactionSequence Writer, TransactionSequence Deleter) ReadStamps(ReadOnlySpan<byte> record)
        => RecordVersionStamp.ReadStamps(record);

    /// <summary>
    /// Reads the version stamps when a record's first bytes name a version of the table.
    /// </summary>
    /// <param name="record">
    /// The record, or at least its first <see cref="VersionPrefixSize"/> bytes when it has as many.
    /// </param>
    /// <param name="objectId">The table's object id.</param>
    /// <param name="writer">The record's writer stamp.</param>
    /// <param name="deleter">The record's deleter stamp.</param>
    /// <returns>
    /// <c>false</c> when the record is shorter than the prefix or names another object: no version
    /// of the table starts that way, and <see cref="Decode"/> reports each of the cases.
    /// </returns>
    internal static bool TryReadStamps(ReadOnlySpan<byte> record, ulong objectId,
        out TransactionSequence writer, out TransactionSequence deleter)
    {
        writer = default;
        deleter = default;
        if (record.Length < VersionPrefixSize)
        {
            return false;
        }

        var reader = new DatabaseKeyReader(record.Slice(StampHeaderSize));
        if (reader.PeekType() != DatabaseType.Int64 || (ulong)reader.ReadInt64() != objectId)
        {
            return false;
        }

        (writer, deleter) = ReadStamps(record);
        return true;
    }

    /// <summary>
    /// Returns a same-length copy of a stamped record with the deleter stamp set —
    /// the tombstone write. Same length means the tombstone always rewrites in
    /// place: a delete can never relocate a record.
    /// </summary>
    internal static byte[] WithDeleter(ReadOnlySpan<byte> record, TransactionSequence deleter)
        => RecordVersionStamp.WithDeleter(record, deleter);

    /// <summary>
    /// Returns a same-length copy of a stamped record with the deleter stamp
    /// cleared — the logical undo of a tombstone.
    /// </summary>
    internal static byte[] WithoutDeleter(ReadOnlySpan<byte> record)
        => RecordVersionStamp.WithoutDeleter(record);

    /// <summary>Attaches the physical location to a confirmed row that fails to decode.</summary>
    internal static object?[] DecodeStored(ReadOnlySpan<byte> record, SqlRowId row,
        SqlCatalogTable table, out TransactionSequence writer, out TransactionSequence deleter, out int storedColumnCount,
        SqlPlanExecutor? executor = null, bool target = false, SqlReadColumns? reads = null)
    {
        try
        {
            return Decode(record, table, out writer, out deleter, out storedColumnCount, executor, target, reads);
        }
        catch (DatabaseTypeException defect)
        {
            throw SqlRowVersions.Corrupt(table, row, string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.StoredRowDecodeFailed, table.Schema, table.Name, table.ObjectId, defect.Message), defect);
        }
    }

    /// <summary>
    /// Decodes a stamped record of a table through one of the table's definitions. The
    /// reader walks through the last requested live column. Unrequested and dropped
    /// components before it are skipped. Components past the definition's physical columns (written under
    /// a later definition) are ignored. Returns how many live columns it walked, so the
    /// caller can resolve absent trailing fields from its bound catalog definition without
    /// confusing them with explicitly stored NULLs: physical ordinals ascend with the live
    /// columns, so the stored columns are always a prefix. Visibility is the caller's decision,
    /// made against its snapshot and the returned version stamps.
    /// </summary>
    /// <remarks>
    /// Every caller reads the record from the table's own page chain, so a record that does not
    /// decode is damaged, not another object's or reclaimed (#1362), and a defect in the part read throws: a
    /// record too short for its stamp header, an object-id prefix that names another object, a
    /// malformed or truncated component, a requested column's component that is neither NULL nor of
    /// the column's storage type, and a value outside its type's range. The caller knows the
    /// record's location and reports it as corrupt. A component of another type cannot be a
    /// version the engine wrote: every value is coerced to its column's type before it is
    /// encoded, and no DDL changes a column's type or reuses a physical ordinal.
    /// </remarks>
    /// <param name="record">The stored record.</param>
    /// <param name="table">The definition to decode through.</param>
    /// <param name="writer">The record's writer stamp.</param>
    /// <param name="deleter">The record's deleter stamp.</param>
    /// <param name="storedColumnCount">The length of the prefix walked, excluding dropped columns.</param>
    /// <param name="executor">The executor that reads the values stored outside the row when they are used.</param>
    /// <param name="target">Reserve the location and writer cells of a write or lock target.</param>
    /// <param name="reads">Live cells to materialize, or null for the complete definition.</param>
    /// <returns>
    /// The live columns' values, by position in <see cref="SqlCatalogTable.Columns"/>. A value stored
    /// outside the row is a <see cref="SqlLargeValue"/>, and no page of it was read.
    /// </returns>
    /// <exception cref="DatabaseTypeException">The record is not a version of the table that decodes through the definition.</exception>
    internal static object?[] Decode(
        ReadOnlySpan<byte> record,
        SqlCatalogTable table,
        out TransactionSequence writer,
        out TransactionSequence deleter,
        out int storedColumnCount,
        SqlPlanExecutor? executor = null, bool target = false, SqlReadColumns? reads = null)
    {
        storedColumnCount = 0;

        if (record.Length < StampHeaderSize)
        {
            throw new DatabaseTypeException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlRowCodecDecodeDatabaseType, record.Length, StampHeaderSize));
        }

        (writer, deleter) = ReadStamps(record);

        try
        {
            var reader = new DatabaseKeyReader(record.Slice(StampHeaderSize));
            ulong objectId = (ulong)reader.ReadInt64();

            if (objectId != table.ObjectId)
            {
                throw new DatabaseTypeException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlRowCodecDecodeDatabaseType2, objectId, table.ObjectId));
            }

            return DecodeColumns(ref reader, table, out storedColumnCount, executor, target, reads);
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException)
        {
            // A temporal component outside its type's range, or a decimal beyond decimal's: the
            // component is well formed, but no value of its type was ever encoded as it.
            throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlRowCodecDecodeDatabaseType3, exception.Message), exception);
        }
    }

    /// <summary>
    /// Appends one typed value as an index-key component: the identity encoding
    /// every key path shares (maintenance, seek bounds, unique-key locks and build
    /// duplicate detection). Strings encode under the column's effective
    /// collation and temporal values encode their <see cref="ToKeyIdentity"/>
    /// form, so for every key type except floating point two keys are byte-equal
    /// exactly when <see cref="SqlValueComparer"/> calls their values equal.
    /// SqlIndexKeyEncoding then normalizes IEEE signed zeros and NaN to SQL
    /// equality/order and applies the declared direction and NULL placement.
    /// The planner retains its conservative floating seek admission.
    /// </summary>
    internal static void AppendKeyValue(DatabaseKeyWriter writer, DatabaseType type, object? value, Collation collation)
    {
        value = SqlLargeValue.Read(value);
        if (value is SqlEnumValue label)
        {
            writer.AppendBinary(label.Label.Key.Span);
            return;
        }
        if (type == DatabaseType.Array && value is SqlArray array)
        {
            Types.Internal.ArrayElements.AppendKey(writer, array.Values, array.Element.Type, collation, AppendKeyValue);
            return;
        }
        if (type == DatabaseType.Character && value is not null)
        {
            AppendValue(writer, DatabaseType.String, value is SqlCharacter character ? character.Text : ((string)value).TrimEnd(' '), collation);
            return;
        }
        if (type == DatabaseType.JsonBinary && value is not null)
        {
            writer.AppendBinary(SqlJsonbValue.Normalize(value).Key);
            return;
        }
        // Equal numbers are equal keys. A row keeps the scale.
        if (value is decimal number) { writer.AppendDecimal(number); return; }
        AppendValue(writer, type, ToKeyIdentity(value), collation);
    }

    /// <summary>
    /// Maps a value to the canonical member of its SQL equality class for key
    /// encoding (#1099). A <c>TIMESTAMP</c> keeps its ticks and drops its
    /// <see cref="DateTimeKind"/> (encoded as <see cref="DateTimeKind.Unspecified"/>;
    /// no time-zone conversion happens, matching the comparer); a
    /// <c>TIMESTAMPTZ</c> becomes the same instant at offset zero. Every other
    /// value is returned unchanged. Rows never pass through this mapping — they
    /// keep the written kind and offset.
    /// </summary>
    internal static object? ToKeyIdentity(object? value) => value switch
    {
        DateTime timestamp when timestamp.Kind != DateTimeKind.Unspecified
            => DateTime.SpecifyKind(timestamp, DateTimeKind.Unspecified),
        DateTimeOffset instant when instant.Offset != TimeSpan.Zero
            => instant.ToUniversalTime(),
        _ => value,
    };

    /// <summary>
    /// Appends one typed value as a self-describing, order-preserving component —
    /// the row encoding, which round-trips the written value exactly (original
    /// strings under Binary, DateTime kinds and DateTimeOffset offsets). Index
    /// keys go through <see cref="AppendKeyValue"/> instead.
    /// </summary>
    internal static void AppendValue(DatabaseKeyWriter writer, DatabaseType type, object? value, Collation? collation = null)
    {
        // Store and index encoders can encounter malformed text (including array
        // elements) or an incomplete spatial value supplied by an embedded caller.
        try { AppendValueCore(writer, type, value, collation); }
        catch (DatabaseTypeException failure)
        {
            throw new SqlExecutionException(SqlEvaluationException.InvalidTextRepresentationCode, failure.Message, failure);
        }
    }

    private static void AppendValueCore(DatabaseKeyWriter writer, DatabaseType type, object? value, Collation? collation)
    {
        value = SqlLargeValue.Read(value);
        if (value is null)
        {
            writer.AppendNull();
            return;
        }

        switch (type)
        {
            case DatabaseType.String when value is SqlEnumValue label: writer.AppendInt32(label.Label.Id); break;
            case DatabaseType.Geometry: writer.AppendGeometry((DatabaseGeometry)value); break;
            case DatabaseType.Geography: writer.AppendGeography((DatabaseGeography)value); break;
            case DatabaseType.Array: DatabaseValueCodec.Append(writer, ((SqlArray)value).ToClr()); break;
            case DatabaseType.Boolean: writer.AppendBoolean((bool)value); break;
            case DatabaseType.Int8: writer.AppendInt8((sbyte)value); break;
            case DatabaseType.Int16: writer.AppendInt16((short)value); break;
            case DatabaseType.Int32: writer.AppendInt32((int)value); break;
            case DatabaseType.Int64: writer.AppendInt64((long)value); break;
            case DatabaseType.Float32: writer.AppendFloat32((float)value); break;
            case DatabaseType.Float64: writer.AppendFloat64((double)value); break;
            case DatabaseType.Decimal when value is decimal: DatabaseValueCodec.Append(writer, value); break;
            case DatabaseType.Character: writer.AppendString(((SqlCharacter)value).Value, collation ?? Collation.Binary); break;
            case DatabaseType.String or DatabaseType.Json: writer.AppendString((string)value, collation ?? Collation.Binary); break;
            case DatabaseType.Binary: writer.AppendBinary((byte[])value); break;
            case DatabaseType.JsonBinary: writer.AppendBinary(SqlJsonbValue.Normalize(value).Text); break;
            case DatabaseType.Date: writer.AppendDate((DateOnly)value); break;
            case DatabaseType.Time: writer.AppendTime((TimeOnly)value); break;
            case DatabaseType.DateTime: writer.AppendDateTime((DateTime)value); break;
            case DatabaseType.DateTimeOffset: writer.AppendDateTimeOffset((DateTimeOffset)value); break;
            case DatabaseType.TimeSpan: writer.AppendTimeSpan((TimeSpan)value); break;
            case DatabaseType.Guid: writer.AppendGuid((Guid)value); break;
            default:
                throw DatabaseException.CreateEngineFailure(SqlExecutionException.UnsupportedCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlRowCodecAppendValueDatabase, type));
        }
    }

    internal static int FixedColumnWidth(DatabaseType type) => type switch
    {
        DatabaseType.Null => 1,
        DatabaseType.Boolean or DatabaseType.Int8 => 2, DatabaseType.Int16 => 3,
        DatabaseType.Int32 or DatabaseType.Float32 or DatabaseType.Date => 5,
        DatabaseType.Int64 or DatabaseType.Float64 or DatabaseType.Time or DatabaseType.TimeSpan => 9,
        DatabaseType.DateTime => 10, DatabaseType.DateTimeOffset => 11, DatabaseType.Guid => 17,
        _ => 0,
    };

    internal static int ComponentLength(ReadOnlySpan<byte> source)
    {
        var reader = new DatabaseKeyReader(source);
        var type = reader.PeekType();
        if (type is DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography)
        {
            // Rewrites can encounter arrays and EWKB in dropped positions.
            // The scalar length walk below assumes one tag per payload.
            return DatabaseValueCodec.EncodeComponent(DatabaseValueCodec.Read(ref reader)).Length;
        }
        reader.Skip(); // Validate geometry/terminators before the length-only walk.
        int fixedWidth = FixedColumnWidth(type);
        if (fixedWidth != 0) { return fixedWidth; }
        if (type == DatabaseType.Decimal)
        {
            if (source[1] > 2) { return 3 + source[2]; }
            if (source[1] == 1) { return 2; }
            return 4 + source[3..].IndexOf(source[1] == 0 ? (byte)255 : (byte)0);
        }
        int position = type == DatabaseType.String ? 2 : 1;
        while (true)
        {
            position += source[position..].IndexOf((byte)0) + 1;
            if (source[position++] == 0) { break; }
        }
        return position;
    }

    private static SqlArray ReadArray(ref DatabaseKeyReader reader, DatabaseTypeInfo element)
    {
        if (reader.PeekType() != DatabaseType.Array || DatabaseValueCodec.Read(ref reader) is not Array values)
        {
            throw new DatabaseTypeException(ErrorMessages.InvalidArray);
        }
        var expected = element.Type switch
        {
            DatabaseType.Character or DatabaseType.Json => DatabaseType.String,
            DatabaseType.JsonBinary => DatabaseType.Binary,
            _ => element.Type,
        };
        if (Types.Internal.ArrayElements.Identify(values) != expected) { throw new DatabaseTypeException(ErrorMessages.InvalidArray); }
        return SqlArray.Create(element, values, isStored: true);
    }

    // A row value is written under the binary collation, so a text component under the pointer's
    // collation is a pointer, whatever the column's type.
    private static object? ReadStored(ref DatabaseKeyReader reader, SqlCatalogTable table, SqlCatalogColumn column, SqlPlanExecutor? executor)
    {
        if (reader.PeekType() != DatabaseType.String || !IsMovable(column)) { return ReadColumn(ref reader, column); }
        var component = reader;
        string text = reader.ReadString(out var collation);
        if (collation.Id == SqlLargeValuePointer.Marker.Id)
        {
            return SqlLargeValuePointer.TryParse(text, out var pointer) ? new SqlLargeValue(executor, table, column, pointer)
                : throw new DatabaseTypeException(ErrorMessages.LargeValuePointerInvalid);
        }
        switch (column.Type.Type)
        {
            case DatabaseType.String or DatabaseType.Json: return text;
            case DatabaseType.Character: return new SqlCharacter(text);
            default:
                reader = component;
                return ReadColumn(ref reader, column);
        }
    }

    internal static object? ReadColumn(ref DatabaseKeyReader reader, SqlCatalogColumn column)
        => column.Enum is { } type && reader.PeekType() != DatabaseType.Null
            ? type.Read(reader.ReadInt32()) : ReadValue(ref reader, column.Type.Type, column.Type.ElementType);

    /// <summary>
    /// Reads one live column's component: NULL, or a value of the column's storage type, which
    /// <see cref="AppendValue"/> chose from the same column type. The typed read checks the
    /// component's type tag, so a component of any other type fails it.
    /// </summary>
    /// <param name="reader">The reader, positioned at the component.</param>
    /// <param name="type">The column's type.</param>
    /// <returns>The value.</returns>
    /// <exception cref="DatabaseTypeException">The component is malformed, truncated, or of another type.</exception>
    internal static object? ReadValue(ref DatabaseKeyReader reader, DatabaseType type, DatabaseTypeInfo? element = null)
    {
        if (reader.PeekType() == DatabaseType.Null)
        {
            return reader.ReadNull();
        }

        return type switch
        {
            DatabaseType.Geometry => reader.ReadGeometry(),
            DatabaseType.Geography => reader.ReadGeography(),
            DatabaseType.Array when element is not null => ReadArray(ref reader, element),
            DatabaseType.Boolean => reader.ReadBoolean(),
            DatabaseType.Int8 => reader.ReadInt8(),
            DatabaseType.Int16 => reader.ReadInt16(),
            DatabaseType.Int32 => reader.ReadInt32(),
            DatabaseType.Int64 => reader.ReadInt64(),
            DatabaseType.Float32 => reader.ReadFloat32(),
            DatabaseType.Float64 => reader.ReadFloat64(),
            DatabaseType.Decimal => reader.ReadDecimal(),
            DatabaseType.Character => new SqlCharacter(reader.ReadString(out _)),
            DatabaseType.String or DatabaseType.Json => reader.ReadString(out _),
            DatabaseType.Binary => reader.ReadBinary(),
            DatabaseType.JsonBinary => SqlJsonbValue.FromCanonical(reader.ReadBinary()),
            DatabaseType.Date => reader.ReadDate(),
            DatabaseType.Time => reader.ReadTime(),
            DatabaseType.DateTime => reader.ReadDateTime(),
            DatabaseType.DateTimeOffset => reader.ReadDateTimeOffset(),
            DatabaseType.TimeSpan => reader.ReadTimeSpan(),
            DatabaseType.Guid => reader.ReadGuid(),
            _ => throw new DatabaseTypeException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlRowCodecReadValueDatabaseType, reader.PeekType(), type)),
        };
    }
}
