using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Sql.Storage;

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
internal static class SqlRowCodec
{
    /// <summary>
    /// The format version of the database's data storage (rows and the index
    /// trees that share its file set) this engine reads and writes, persisted in
    /// the catalog. Format 47 adds posting roots and analyzer identities to the index catalog.
    /// Format 46 stores one ordered registration per physical index.
    /// Format 45 added enum label IDs and immutable index order keys.
    /// Format 44 adds array descriptors and variable-length array components.
    /// Format 43 stores generation kinds, expressions and resolved calls in table extension 10.
    /// Format 42 introduced canonical JSONB text and indexes its structural comparison key.
    /// Format 41 records ordered INCLUDE columns and their leaf payload tuple.
    /// Format 40 stores foreign-key timing in table extension 9.
    /// Format 39 added physical index owners. Format 38 added hash-only applied-schema history (kind 20, #1779);
    /// 37 requires joint publication for every deferred migration (#1778);
    /// 36 makes zero key order ASC NULLS FIRST, matching ORDER BY (#1787);
    /// 35 separates joint index tree ownership from its logical table (#1777);
    /// 34 distinguishes Joint/ kind-9 intents from per-step 49a jobs (#1447);
    /// 33 fences the SQL/JSON contextual function names and their quoted ordinary-call rendering (#1722); 32 adds directed index keys (#1631); 31 adds partial predicates (#1630); 30 adds ON UPDATE (#1723); 29 adds owned identities (#1717); 28 adds standalone sequences and shared durable allocation (#1717);
    /// 27 records TYPE default assignment coercion separately from ordinary defaults (#1447);
    /// 26 fences changed temporal DEFAULT and frozen missing-value text (#1422);
    /// 25 admits distinct predicates, Boolean tests and LIKE ESCAPE in persisted SQL (#1111);
    /// 24 admits explicit NULL placement in persisted view query text (#1112);
    /// 23 adds persisted read-only views (#1124);
    /// 22 quotes STRING_AGG and LISTAGG identifiers in persisted SQL (#1115);
    /// 21 adds first-class SQL namespaces (catalog kind 15, #1030);
    /// 20 admits the three additional persisted referential delete actions (#1121);
    /// 19 quotes PERCENT and TIES identifiers in persisted canonical SQL (#1107);
    /// 18 quotes newly executable T1 function names and BOTH/LEADING/TRAILING in persisted canonical SQL (#1120);
    /// 17 freezes ADD COLUMN missing values separately from insert defaults (table extension 6, #1122);
    /// 16 quotes SEARCH and MATERIALIZED identifiers in persisted canonical SQL (#1116);
    /// 15 adds identity metadata and durable identity counter records (#1123);
    /// 14 gates the FROM join-tree canonical definition shape (#1109); 13 gates the expanded built-in type-name vocabulary (#1108), which
    /// takes precedence over same-named domains; 12 gives CHAR its own catalog identity and trims its index keys;
    /// 11 added durable table reclamation intents and owner-tagged index pages;
    /// 10 adds SQL definitions and script receipts; 9 adds durable pending migration intents (49a) to generation-stamped format 8, with
    /// format 7's row and index layout unchanged. Format 7 = format 6's rows, index trees and physical column layout, with
    /// each column's domain name in its table's catalog record (table-record extension
    /// version 4, phase E3): a column of a domain stores its base type, and the name lets
    /// an opening engine bind the domain again. Earlier versions — 6 (each table's
    /// physical column layout in its catalog record, table-record extension version 3:
    /// a dropped column keeps its physical ordinal, rows are decoded through that
    /// layout, and DROP COLUMN rewrites no row, #1241), 5 (DROP COLUMN spliced the column out of every stored version, so
    /// the catalog recorded no dropped columns; index keys encode the temporal
    /// identity, <see cref="ToKeyIdentity"/>, in index trees of B-tree page format 2,
    /// which order entries by key, entry reference and writer, #1194), 4 (the same
    /// rows, with index trees of B-tree page format 1, ordered by key alone), 3 (the
    /// kind and offset inside temporal keys), 2 (records in the shared page stream)
    /// and 1 (pre-MVCC unstamped records) — are history: a database is created on
    /// this version, and an existing one on any other version is refused at open.
    /// There is no upgrade path (owner decisions of 2026-10-01 and 2026-10-02;
    /// upgrades are #1152).
    /// </summary>
    internal const int RecordSpaceFormatVersion = 47;

    /// <summary>
    /// The size of the fixed version-stamp header preceding the tuple payload.
    /// </summary>
    internal const int StampHeaderSize = RecordVersionStamp.HeaderSize;

    /// <summary>
    /// Encodes a row version under a table definition: one component per physical column up
    /// to the last stored one. Earlier dropped and virtual ordinals contain only NULL.
    /// </summary>
    /// <param name="table">The definition the version is written under.</param>
    /// <param name="values">The live columns' values, by position in <see cref="SqlCatalogTable.Columns"/>.</param>
    /// <param name="writer">The writing transaction's stamp.</param>
    /// <returns>The stamped record.</returns>
    internal static byte[] Encode(SqlCatalogTable table, object?[] values, TransactionSequence writer)
    {
        var writerCodec = new DatabaseKeyWriter();
        writerCodec.AppendInt64((long)table.ObjectId);

        // A virtual slot has no payload. Omit the entire absent tail and
        // keep a NULL marker only when a later stored column needs its offset.
        int last = table.Columns.Count - 1;
        if (table.HasVirtualColumns)
        {
            while (last >= 0 && table.Columns[last].IsVirtual) { last--; }
        }
        int stored = last < 0 ? 0 : table.GetPhysicalOrdinal(last) + 1;
        var dropped = table.DroppedColumnOrdinals;
        for (int physical = 0, column = 0, next = 0; physical < stored; physical++)
        {
            if (next < dropped.Count && dropped[next] == physical)
            {
                next++;
                writerCodec.AppendNull();
                continue;
            }

            if (table.Columns[column].IsVirtual) { writerCodec.AppendNull(); }
            else if (table.Columns[column].Enum is { } type && values[column] is { } value)
            {
                writerCodec.AppendInt32(type.Convert(value).Label.Id);
            }
            else { AppendValue(writerCodec, table.Columns[column].Type.Type, values[column]); }
            column++;
        }

        byte[] payload = writerCodec.ToArray();
        var record = new byte[StampHeaderSize + payload.Length];
        RecordVersionStamp.WriteWriter(record, writer);
        // Deleter starts at zero (no visible delete); bytes are already zeroed.
        payload.CopyTo(record.AsSpan(StampHeaderSize));
        if (record.Length > SlottedPage.MaxRecordSize)
        {
            // PostgreSQL heap/hio.c:527-534 rejects an oversized tuple before heap mutation.
            throw SqlEvaluationException.RowTooLarge($"{table.Schema}.{table.Name}", record.Length, SlottedPage.MaxRecordSize);
        }
        return record;
    }

    /// <summary>
    /// Reads the version stamps from a stamped record.
    /// </summary>
    internal static (TransactionSequence Writer, TransactionSequence Deleter) ReadStamps(ReadOnlySpan<byte> record)
        => RecordVersionStamp.ReadStamps(record);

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

    /// <summary>
    /// Decodes a stamped record of a table through one of the table's definitions. Every
    /// physical component up to the definition's <see cref="SqlCatalogTable.PhysicalColumnCount"/>
    /// that the record stores is walked; a component at a dropped ordinal is skipped without
    /// being materialized, and components past the definition's physical columns (written under
    /// a later definition) are ignored. Returns how many live columns the record stores, so the
    /// caller can resolve absent trailing fields from its bound catalog definition without
    /// confusing them with explicitly stored NULLs: physical ordinals ascend with the live
    /// columns, so the stored columns are always a prefix. Visibility is the caller's decision,
    /// made against its snapshot and the returned version stamps.
    /// </summary>
    /// <remarks>
    /// Every caller reads the record from the table's own page chain, so a record that does not
    /// decode is damaged, not another object's or reclaimed (#1362), and every defect throws: a
    /// record too short for its stamp header, an object-id prefix that names another object, a
    /// malformed or truncated component, a live column's component that is neither NULL nor of
    /// the column's storage type, and a value outside its type's range. The caller knows the
    /// record's location and reports it as corrupt. A component of another type cannot be a
    /// version the engine wrote: every value is coerced to its column's type before it is
    /// encoded, and no DDL changes a column's type or reuses a physical ordinal.
    /// </remarks>
    /// <param name="record">The stored record.</param>
    /// <param name="table">The definition to decode through.</param>
    /// <param name="writer">The record's writer stamp.</param>
    /// <param name="deleter">The record's deleter stamp.</param>
    /// <param name="storedColumnCount">How many of the definition's live columns the record stores.</param>
    /// <returns>The live columns' values, by position in <see cref="SqlCatalogTable.Columns"/>.</returns>
    /// <exception cref="DatabaseTypeException">The record is not a version of the table that decodes through the definition.</exception>
    internal static object?[] Decode(
        ReadOnlySpan<byte> record,
        SqlCatalogTable table,
        out TransactionSequence writer,
        out TransactionSequence deleter,
        out int storedColumnCount)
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

            var values = new object?[table.Columns.Count];
            var dropped = table.DroppedColumnOrdinals;

            for (int physical = 0, next = 0; physical < table.PhysicalColumnCount && !reader.IsAtEnd; physical++)
            {
                // A record that ends early was written before the columns it lacks were added.
                if (next < dropped.Count && dropped[next] == physical)
                {
                    next++;
                    ValidateStorageType(reader.PeekType());
                    reader.Skip();
                    continue;
                }

                var column = table.Columns[storedColumnCount];
                values[storedColumnCount] = ReadColumn(ref reader, column);
                storedColumnCount++;
            }

            return values;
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
            writer.AppendString(value is SqlCharacter character ? character.Text : ((string)value).TrimEnd(' '), collation);
            return;
        }
        if (type == DatabaseType.JsonBinary && value is not null)
        {
            writer.AppendBinary(SqlJsonbValue.Normalize(value).Key);
            return;
        }
        AppendValue(writer, type, ToKeyIdentity(value), collation);
    }

    /// <summary>
    /// Bounds a complete key component, including its tag, collation and terminator.
    /// Unknown/unbounded families have no proof. Witnesses go through the real encoder;
    /// SqlIndexKeyEncodingTests checks all scalar families and every Unicode scalar
    /// against these witnesses (including collation expansion and zero escaping).
    /// </summary>
    internal static bool TryGetMaximumKeyLength(DatabaseTypeInfo type, Collation collation, out long length)
    {
        length = 0;
        if (type.Type is DatabaseType.String or DatabaseType.Character)
        {
            if (type.MaxLength is not > 0 || !collation.IsIndexBacked) { return false; }
            // SQL widths count Unicode scalars. Binary/simple case folding emits at
            // most one four-byte scalar; accent folding's longest output is
            // U+16D6A's three four-byte scalars in Unicode 17. U+0000's two-byte
            // escape is smaller. The exhaustive codec oracle pins this maximum.
            string witness = collation == Collation.CaseAccentInsensitive ? "\U00016D6A" : "\U0010FFFF";
            var textWriter = new DatabaseKeyWriter();
            AppendKeyValue(textWriter, DatabaseType.String, string.Empty, collation);
            int overhead = textWriter.Length;
            textWriter.Reset();
            AppendKeyValue(textWriter, DatabaseType.String, witness, collation);
            length = overhead + (long)type.MaxLength.Value * (textWriter.Length - overhead);
            return true;
        }

        // Fixed-width codecs have the same length for every non-NULL value.
        // Decimal's longest significand has 29 digits; its sign/exponent and
        // terminator have fixed widths for either sign, independently of scale.
        object? maximum = type.Type switch
        {
            DatabaseType.Boolean => true,
            DatabaseType.Int8 => sbyte.MaxValue,
            DatabaseType.Int16 => short.MaxValue,
            DatabaseType.Int32 => int.MaxValue,
            DatabaseType.Int64 => long.MaxValue,
            DatabaseType.Float32 => float.MaxValue,
            DatabaseType.Float64 => double.MaxValue,
            DatabaseType.Decimal => decimal.MaxValue,
            DatabaseType.Date => DateOnly.MaxValue,
            DatabaseType.Time => TimeOnly.MaxValue,
            DatabaseType.DateTime => DateTime.MaxValue,
            DatabaseType.DateTimeOffset => DateTimeOffset.MaxValue,
            DatabaseType.TimeSpan => TimeSpan.MaxValue,
            DatabaseType.Guid => Guid.Empty,
            _ => null,
        };
        if (maximum is null) { return false; }
        var writer = new DatabaseKeyWriter();
        AppendKeyValue(writer, type.Type, maximum, collation);
        length = writer.Length;
        writer.Reset();
        AppendKeyValue(writer, type.Type, null, collation);
        length = Math.Max(length, writer.Length);
        return true;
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
        ValidateStorageType(type);
        if (value is null)
        {
            writer.AppendNull();
            return;
        }

        switch (type)
        {
            case DatabaseType.String when value is SqlEnumValue label: writer.AppendInt32(label.Label.Id); break;
            case DatabaseType.Array: DatabaseValueCodec.Append(writer, ((SqlArray)value).ToClr()); break;
            case DatabaseType.Boolean: writer.AppendBoolean((bool)value); break;
            case DatabaseType.Int8: writer.AppendInt8((sbyte)value); break;
            case DatabaseType.Int16: writer.AppendInt16((short)value); break;
            case DatabaseType.Int32: writer.AppendInt32((int)value); break;
            case DatabaseType.Int64: writer.AppendInt64((long)value); break;
            case DatabaseType.Float32: writer.AppendFloat32((float)value); break;
            case DatabaseType.Float64: writer.AppendFloat64((double)value); break;
            case DatabaseType.Decimal: writer.AppendDecimal((decimal)value); break;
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
                throw new DatabaseException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlRowCodecAppendValueDatabase, type));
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

    // The shared reader understands spatial components. The SQL variable-width
    // length walk only knows scalar terminators and must never scan an EWKB body.
    private static void ValidateStorageType(DatabaseType type)
    {
        if (type is DatabaseType.Geometry or DatabaseType.Geography)
        {
            throw new SqlExecutionException(SqlExecutionException.UnsupportedCode,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnStorageUnsupported, type));
        }
    }

    internal static int ComponentLength(ReadOnlySpan<byte> source)
    {
        var reader = new DatabaseKeyReader(source);
        var type = reader.PeekType();
        ValidateStorageType(type);
        if (type == DatabaseType.Array)
        {
            // Joint rewrite sizing can encounter arrays in dropped positions.
            // The scalar length walk below assumes one tag per payload.
            return DatabaseValueCodec.EncodeComponent(DatabaseValueCodec.Read(ref reader)).Length;
        }
        reader.Skip(); // Validate geometry/terminators before the length-only walk.
        int fixedWidth = FixedColumnWidth(type);
        if (fixedWidth != 0) { return fixedWidth; }
        if (type == DatabaseType.Decimal)
        {
            if (source[1] == 1) { return 2; }
            return 4 + source[3..].IndexOf(source[1] == 0 ? (byte)255 : (byte)0);
        }
        int position = type == DatabaseType.String ? 2 : 1;
        while (true)
        {
            position += source[position..].IndexOf((byte)0) + 1;
            if (source[position++] == 0) { break; }
        }
        if (type == DatabaseType.String && !Collation.FromId(source[1]).IsIndexBacked)
        { position += 4 + BinaryPrimitives.ReadInt32BigEndian(source[position..]); }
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
        return SqlArray.Create(element, values);
    }

    private static byte[] ReadBinary(ref DatabaseKeyReader reader)
    {
        byte[] value = reader.ReadBinary();
        // ReadEscaped owns nonempty payloads; its empty List.ToArray uses Array.Empty<byte>().
        return value.Length == 0 ? new byte[0] : value;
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
        ValidateStorageType(type);
        if (reader.PeekType() == DatabaseType.Null)
        {
            return reader.ReadNull();
        }

        return type switch
        {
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
            DatabaseType.Binary => ReadBinary(ref reader),
            DatabaseType.JsonBinary => SqlJsonbValue.FromCanonical(ReadBinary(ref reader)),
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
