using System;
using System.Globalization;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

/// <summary>
/// The row codec's physical layout (#1241): a version stores one component per physical
/// column up to its last live one, a dropped column keeps its physical ordinal, and every definition of a table
/// decodes every version of it onto the right columns. The definitions below are the
/// life of one table: created, a middle column dropped, the name re-added (a new physical
/// ordinal at the end), then the last physical column dropped.
/// </summary>
public sealed class SqlRowCodecTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Projected decoding validates the walked prefix and leaves a damaged tail alone")]
    public void Decode_UnreadComponents_ShouldStopAfterTheLastReadColumn()
    {
        // Arrange
        var select = (SqlSelectExpression)SqlQueryRequest.FromSql("SELECT id FROM t").Statement.SqlExpression;
        var reads = new SqlReadColumns(_created, select.From[0].Table);
        byte[] record = SqlRowCodec.Encode(_created, [7, "text", 5m, _tokenValue], new TransactionSequence(1))[..^1];

        // Act
        var empty = SqlRowCodec.Decode(record, _created, out _, out _, out int none, reads: reads);
        reads.Mark(0);
        var projected = SqlRowCodec.Decode(record, _created, out _, out _, out int walked, reads: reads);

        // Assert
        empty.Length.ShouldBe(4);
        none.ShouldBe(0);
        walked.ShouldBe(1);
        projected[0].ShouldBe(7);
        Should.Throw<DatabaseTypeException>(() => SqlRowCodec.Decode(record, _created, out _, out _, out _));
        reads.Mark(2);
        record[SqlRowCodec.VersionPrefixSize + 5] = 255;
        Should.Throw<DatabaseTypeException>(() => SqlRowCodec.Decode(record, _created, out _, out _, out _, reads: reads));
        record[SqlRowCodec.VersionPrefixSize - 1] ^= 1;
        Should.Throw<DatabaseTypeException>(() => SqlRowCodec.Decode(record, _created, out _, out _, out _,
            reads: new SqlReadColumns(_created, reads.Reference)));
    }

    private const ulong objectId = 42;

    private static readonly SqlCatalogColumn _id = new("id", new DatabaseTypeInfo(DatabaseType.Int32));
    private static readonly SqlCatalogColumn _note = new("note", new DatabaseTypeInfo(DatabaseType.String));
    private static readonly SqlCatalogColumn _amount = new("amount", new DatabaseTypeInfo(DatabaseType.Decimal));
    private static readonly SqlCatalogColumn _token = new("token", new DatabaseTypeInfo(DatabaseType.Guid));
    private static readonly SqlCatalogColumn _noteAgain = new("note", new DatabaseTypeInfo(DatabaseType.Int64));

    private static readonly Guid _tokenValue = Guid.Parse("5b8f8a59-7a2c-4b45-9d55-0a4d3a5f0c11");

    /// <summary>(id, note, amount, token): physical ordinals 0-3.</summary>
    private static readonly SqlCatalogTable _created = new(objectId, "dbo", "t", [_id, _note, _amount, _token]);

    /// <summary>note dropped: (id, amount, token) at physical 0, 2, 3.</summary>
    private static readonly SqlCatalogTable _noteDropped = new(objectId, "dbo", "t", [_id, _amount, _token], droppedColumnOrdinals: [1]);

    /// <summary>note re-added as a BIGINT: (id, amount, token, note) at physical 0, 2, 3, 4.</summary>
    private static readonly SqlCatalogTable _noteReadded = new(objectId, "dbo", "t", [_id, _amount, _token, _noteAgain], droppedColumnOrdinals: [1]);

    /// <summary>the re-added note dropped too: (id, amount, token) at physical 0, 2, 3.</summary>
    private static readonly SqlCatalogTable _bothDropped = new(objectId, "dbo", "t", [_id, _amount, _token], droppedColumnOrdinals: [4, 1]);

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial cells round-trip and their length stops before the next field")]
    [InlineData(DatabaseType.Geometry)]
    [InlineData(DatabaseType.Geography)]
    public void ReadValue_SpatialCell_ShouldRoundTrip(DatabaseType type)
    {
        object value = type == DatabaseType.Geometry
            ? DatabaseGeometry.Parse("POINT(1 2)")
            : DatabaseGeography.Parse("POINT(1 2)");
        var bytes = DatabaseValueCodec.EncodeComponent(value);

        var writer = new DatabaseKeyWriter();
        SqlRowCodec.AppendValue(writer, type, value);
        writer.AppendInt32(123);
        var row = writer.ToArray();
        SqlRowCodec.ComponentLength(row).ShouldBe(bytes.Length);
        var reader = new DatabaseKeyReader(row);
        SqlRowCodec.ReadValue(ref reader, type).ShouldBe(value);
        reader.ReadInt32().ShouldBe(123);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Row codec: Should measure a decimal of a row and of a key up to the next field")]
    [InlineData("1.50")]
    [InlineData("-79228162514264337593543950335")]
    [InlineData("0.00")]
    public void ComponentLength_Decimal_ShouldStopBeforeTheNextField(string text)
    {
        // Arrange
        decimal value = decimal.Parse(text, CultureInfo.InvariantCulture);
        var row = new DatabaseKeyWriter();
        SqlRowCodec.AppendValue(row, DatabaseType.Decimal, value);
        int rowLength = row.Length;
        row.AppendInt32(-1);
        var key = new DatabaseKeyWriter();
        SqlRowCodec.AppendKeyValue(key, DatabaseType.Decimal, value, Collation.Binary);
        int keyLength = key.Length;
        key.AppendInt32(-1);

        // Act
        int ofRow = SqlRowCodec.ComponentLength(row.ToArray());
        int ofKey = SqlRowCodec.ComponentLength(key.ToArray());

        // Assert
        ofRow.ShouldBe(rowLength);
        ofKey.ShouldBe(keyLength);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a dropped column keeps its physical ordinal and a re-added name takes a new one")]
    public void Layout_DropAndReAdd_ShouldKeepAndAppendPhysicalOrdinals()
    {
        _created.PhysicalColumnCount.ShouldBe(4);
        Enumerable.Range(0, 4).Select(_created.GetPhysicalOrdinal).ShouldBe([0, 1, 2, 3]);

        _noteDropped.PhysicalColumnCount.ShouldBe(4);
        _noteDropped.DroppedColumnOrdinals.ShouldBe([1]);
        Enumerable.Range(0, 3).Select(_noteDropped.GetPhysicalOrdinal).ShouldBe([0, 2, 3]);

        _noteReadded.PhysicalColumnCount.ShouldBe(5);
        Enumerable.Range(0, 4).Select(_noteReadded.GetPhysicalOrdinal).ShouldBe([0, 2, 3, 4]);

        _bothDropped.PhysicalColumnCount.ShouldBe(5);
        _bothDropped.DroppedColumnOrdinals.ShouldBe([1, 4]);
        Enumerable.Range(0, 3).Select(_bothDropped.GetPhysicalOrdinal).ShouldBe([0, 2, 3]);
        Should.Throw<ArgumentOutOfRangeException>(() => _bothDropped.GetPhysicalOrdinal(3));
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a dropped ordinal outside the physical columns or listed twice is refused")]
    [InlineData(new[] { -1 })]
    [InlineData(new[] { 3 })]
    [InlineData(new[] { 1, 1 })]
    public void Layout_InvalidDroppedOrdinals_ShouldBeRefused(int[] dropped)
    {
        Should.Throw<ArgumentException>(() => new SqlCatalogTable(objectId, "dbo", "t", [_id, _amount], droppedColumnOrdinals: dropped))
            .ParamName.ShouldBe("droppedColumnOrdinals");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a version written after a drop stores NULL at the dropped ordinal")]
    public void Encode_AfterDrop_ShouldStoreNullAtTheDroppedOrdinal()
    {
        // Act
        byte[] record = SqlRowCodec.Encode(_noteDropped, [7, 12.50m, _tokenValue], new TransactionSequence(5));

        // Assert: byte-identical to the version the created definition writes with a NULL note.
        record.ShouldBe(SqlRowCodec.Encode(_created, [7, null, 12.50m, _tokenValue], new TransactionSequence(5)));
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a version stores nothing past its last live column, and a later column reads as its missing tail")]
    public void Encode_AfterTrailingDrop_ShouldStoreNothingPastTheLastLiveColumn()
    {
        // Arrange: the re-added note (physical 4) dropped again, then another column added at 5.
        var extra = new SqlCatalogColumn("extra", new DatabaseTypeInfo(DatabaseType.Int32));
        var extraAdded = new SqlCatalogTable(objectId, "dbo", "t", [_id, _amount, _token, extra], droppedColumnOrdinals: [1, 4]);

        // Act
        byte[] record = SqlRowCodec.Encode(_bothDropped, [4, 5.00m, _tokenValue], new TransactionSequence(6));

        // Assert: no component for the trailing dropped ordinal, so the version is the one the
        // layout without it writes, and a column added afterwards is the version's missing tail.
        record.ShouldBe(SqlRowCodec.Encode(_noteDropped, [4, 5.00m, _tokenValue], new TransactionSequence(6)));
        Decode(record, _bothDropped, out int stored).ShouldBe(new object?[] { 4, 5.00m, _tokenValue });
        stored.ShouldBe(3);
        Decode(record, extraAdded, out stored).ShouldBe(new object?[] { 4, 5.00m, _tokenValue, null });
        stored.ShouldBe(3, "extra was added after the version was written, so it reads its default");

        byte[] withExtra = SqlRowCodec.Encode(extraAdded, [4, 5.00m, _tokenValue, 11], new TransactionSequence(7));
        withExtra.Length.ShouldBe(record.Length + 1 + 5, "a one-byte NULL at the now-inner dropped ordinal 4, then extra's INT");
        Decode(withExtra, extraAdded, out stored).ShouldBe(new object?[] { 4, 5.00m, _tokenValue, 11 });
        stored.ShouldBe(4);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: every definition decodes every version of the table onto the right columns")]
    public void Decode_EveryDefinitionOverEveryVersion_ShouldReadEachValueInItsColumn()
    {
        // Arrange: one version written under each definition.
        byte[] beforeDrop = SqlRowCodec.Encode(_created, [1, "dropped text", 1.25m, _tokenValue], new TransactionSequence(3));
        byte[] afterDrop = SqlRowCodec.Encode(_noteDropped, [2, 2.50m, _tokenValue], new TransactionSequence(4));
        byte[] afterReAdd = SqlRowCodec.Encode(_noteReadded, [3, 3.75m, _tokenValue, 99L], new TransactionSequence(5));
        byte[] afterBoth = SqlRowCodec.Encode(_bothDropped, [4, 5.00m, _tokenValue], new TransactionSequence(6));

        // Act / Assert: the dropped note's value is never read again, the re-added note
        // never reads it, and a definition bound before a drop reads nothing for the dropped
        // column from a later version: a stored NULL, or the missing tail past a trailing
        // drop. (No statement decodes that pairing: its snapshot predates its binding.)
        Decode(beforeDrop, _created).ShouldBe(new object?[] { 1, "dropped text", 1.25m, _tokenValue });
        Decode(afterDrop, _created).ShouldBe(new object?[] { 2, null, 2.50m, _tokenValue });
        Decode(afterReAdd, _created).ShouldBe(new object?[] { 3, null, 3.75m, _tokenValue });

        Decode(beforeDrop, _noteDropped).ShouldBe(new object?[] { 1, 1.25m, _tokenValue });
        Decode(afterDrop, _noteDropped).ShouldBe(new object?[] { 2, 2.50m, _tokenValue });
        Decode(afterReAdd, _noteDropped).ShouldBe(new object?[] { 3, 3.75m, _tokenValue });
        Decode(afterBoth, _noteDropped).ShouldBe(new object?[] { 4, 5.00m, _tokenValue });

        Decode(beforeDrop, _noteReadded, out int stored).ShouldBe(new object?[] { 1, 1.25m, _tokenValue, null });
        stored.ShouldBe(3, "the re-added note is part of the missing tail of a version written before it");
        Decode(afterReAdd, _noteReadded, out stored).ShouldBe(new object?[] { 3, 3.75m, _tokenValue, 99L });
        stored.ShouldBe(4);
        Decode(afterBoth, _noteReadded, out stored).ShouldBe(new object?[] { 4, 5.00m, _tokenValue, null });
        stored.ShouldBe(3, "a version written after the second drop stores nothing past token, its last live column");

        Decode(afterReAdd, _bothDropped).ShouldBe(new object?[] { 3, 3.75m, _tokenValue });
        Decode(afterBoth, _bothDropped).ShouldBe(new object?[] { 4, 5.00m, _tokenValue });
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a dropped component is skipped without being read as a value, stamps preserved")]
    public void Decode_DroppedComponent_ShouldBeSkippedWithTheStamps()
    {
        // Arrange: the largest storable version whose dropped component is a long string.
        int overhead = SqlRowCodec.Encode(_created, [7, "", 12.50m, _tokenValue], new TransactionSequence(5)).Length;
        byte[] record = SqlRowCodec.WithDeleter(
            SqlRowCodec.Encode(_created, [7, new string('x', SlottedPage.MaxRecordSize - overhead), 12.50m, _tokenValue], new TransactionSequence(5)),
            new TransactionSequence(9));

        // Act
        var values = SqlRowCodec.Decode(record, _noteDropped, out var writer, out var deleter, out int stored);

        // Assert
        record.Length.ShouldBe(SlottedPage.MaxRecordSize);
        values.ShouldBe(new object?[] { 7, 12.50m, _tokenValue });
        writer.ShouldBe(new TransactionSequence(5));
        deleter.ShouldBe(new TransactionSequence(9));
        stored.ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a version that ends inside the dropped columns stores only its leading live columns")]
    public void Decode_VersionEndingAtADroppedOrdinal_ShouldCountOnlyStoredLiveColumns()
    {
        // Arrange: written when the table was (id, note).
        var original = new SqlCatalogTable(objectId, "dbo", "t", [_id, _note]);
        byte[] record = SqlRowCodec.Encode(original, [7, "n"], new TransactionSequence(3));
        var noteDroppedAmountAdded = new SqlCatalogTable(objectId, "dbo", "t", [_id, _amount], droppedColumnOrdinals: [1]);

        // Act
        var values = SqlRowCodec.Decode(record, noteDroppedAmountAdded, out _, out _, out int stored);

        // Assert: amount is the missing tail, not the dropped note's value.
        values.ShouldBe(new object?[] { 7, null });
        stored.ShouldBe(1);
    }

    /// <summary>
    /// Every record a decode meets comes from the table's own page chain, so a record of another
    /// object, or one too short for its stamps, is damaged rather than skipped (#1362). Before,
    /// both decoded as "not this table's" and the executor dropped the row.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a record of another object or without a stamp header fails to decode (#1362)")]
    public void Decode_ForeignOrShortRecord_ShouldThrow()
    {
        // Arrange
        byte[] record = SqlRowCodec.Encode(_created, [7, "n", 1m, _tokenValue], new TransactionSequence(3));
        var other = new SqlCatalogTable(objectId + 1, "dbo", "other", [_id, _note, _amount, _token]);

        // Act
        var foreign = Should.Throw<DatabaseTypeException>(() => SqlRowCodec.Decode(record, other, out _, out _, out _));
        var shortRecord = Should.Throw<DatabaseTypeException>(
            () => SqlRowCodec.Decode(record.AsSpan(0, SqlRowCodec.StampHeaderSize - 1), _created, out _, out _, out _));
        var prefixOnly = Should.Throw<DatabaseTypeException>(
            () => SqlRowCodec.Decode(record.AsSpan(0, SqlRowCodec.StampHeaderSize), _created, out _, out _, out _));

        // Assert
        foreign.Message.ShouldContain($"names object {objectId}, not the table's object {objectId + 1}", Case.Sensitive);
        shortRecord.Message.ShouldContain("fewer than its 16-byte version-stamp header", Case.Sensitive);
        prefixOnly.Message.ShouldContain("no further components", Case.Sensitive);
    }

    /// <summary>
    /// A component whose tag names a well-formed value of another type is not a version the
    /// engine wrote: every value is coerced to its column's type before it is encoded. Before
    /// #1362 the decode read whatever type the tag named, so an INT column produced a float.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a component of another type than its column's fails to decode (#1362)")]
    public void Decode_ComponentOfAnotherType_ShouldThrow()
    {
        // Arrange: id's INT tag rewritten as a REAL's, which has the same four-byte width.
        byte[] record = SqlRowCodec.Encode(_created, [7, "n", 1m, _tokenValue], new TransactionSequence(3));
        record[idComponentOffset].ShouldBe((byte)DatabaseType.Int32);
        record[idComponentOffset] = (byte)DatabaseType.Float32;

        // Act
        var failure = Should.Throw<DatabaseTypeException>(() => SqlRowCodec.Decode(record, _created, out _, out _, out _));

        // Assert
        failure.Message.ShouldBe("Expected a Int32 component but found Float32.");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a malformed or truncated component fails to decode, a missing tail does not (#1362)")]
    public void Decode_MalformedOrTruncatedComponent_ShouldThrow()
    {
        // Arrange
        byte[] record = SqlRowCodec.Encode(_created, [7, "n", 1m, _tokenValue], new TransactionSequence(3));
        byte[] invalidTag = record.ToArray();
        invalidTag[idComponentOffset] = 0xEE;

        // Act
        var malformed = Should.Throw<DatabaseTypeException>(() => SqlRowCodec.Decode(invalidTag, _created, out _, out _, out _));
        var truncated = Should.Throw<DatabaseTypeException>(
            () => SqlRowCodec.Decode(record.AsSpan(0, idComponentOffset + 3), _created, out _, out _, out _));
        var missingTail = SqlRowCodec.Decode(record.AsSpan(0, idComponentOffset + 5), _created, out _, out _, out int stored);

        // Assert: a record that ends between components is a version written before the
        // columns it lacks; one that ends inside a component is damaged.
        malformed.Message.ShouldBe("Expected a Int32 component but found 238.");
        truncated.Message.ShouldBe("Malformed key: truncated component.");
        missingTail.ShouldBe(new object?[] { 7, null, null, null });
        stored.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Row codec: a well-formed component whose value is outside its type fails to decode (#1362)")]
    public void Decode_ValueOutsideItsType_ShouldThrow()
    {
        // Arrange: a DATE whose stored day number is past DateOnly.MaxValue.
        var day = new SqlCatalogColumn("day", new DatabaseTypeInfo(DatabaseType.Date));
        var table = new SqlCatalogTable(objectId, "dbo", "days", [day]);
        byte[] record = SqlRowCodec.Encode(table, [new DateOnly(2026, 10, 9)], new TransactionSequence(3));
        int dayNumber = idComponentOffset + 1;
        record.AsSpan(dayNumber, 4).Fill(0xFF);

        // Act
        var failure = Should.Throw<DatabaseTypeException>(() => SqlRowCodec.Decode(record, table, out _, out _, out _));

        // Assert
        failure.Message.ShouldBe("Malformed key: the Date component is outside the range of its type.");
    }

    /// <summary>The offset of the first column's type tag: the stamps, then the object-id prefix (a tag and eight bytes).</summary>
    private const int idComponentOffset = SqlRowCodec.StampHeaderSize + 9;

    private static object?[] Decode(byte[] record, SqlCatalogTable table) => Decode(record, table, out _);

    private static object?[] Decode(byte[] record, SqlCatalogTable table, out int stored)
        => SqlRowCodec.Decode(record, table, out _, out _, out stored);
}
