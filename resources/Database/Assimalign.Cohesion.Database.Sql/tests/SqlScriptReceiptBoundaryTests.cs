using System.Globalization;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

using Codec = Assimalign.Cohesion.Database.Sql.Catalog.SqlCatalog.ScriptReceiptCodec;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks exact byte boundaries of the catalog receipt header and continuations.
/// </summary>
public sealed class SqlScriptReceiptBoundaryTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Records the encoded sizes for each case.
    /// </summary>
    /// <param name="output">The current test's output.</param>
    public SqlScriptReceiptBoundaryTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// Uses the catalog API directly to exercise the header independently of script builder limits.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Encode: A receipt header can fill a slot but cannot exceed it")]
    public void Encode_HeaderAtRecordLimit_ShouldRefuseOneAdditionalByte()
    {
        // Arrange
        static SqlCatalogScript Create(string name) => new(name, new string('a', 64), 1, 0, 0, 0);
        int overhead = Codec.Encode(Create("s")).Single().Length - 1;
        string name = new('s', SlottedPage.MaxRecordSize - overhead);

        // Act
        var encoded = Codec.Encode(Create(name));
        var failure = Should.Throw<SqlCatalogException>(() => Codec.Encode(Create(name + "s")));

        // Assert
        encoded.ShouldHaveSingleItem().Length.ShouldBe(SlottedPage.MaxRecordSize);
        Codec.Decode(encoded).Name.ShouldBe(name);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05042");
        failure.Message.ShouldContain((SlottedPage.MaxRecordSize + 1).ToString(CultureInfo.CurrentCulture), Case.Sensitive);
        failure.Message.ShouldContain(SlottedPage.MaxRecordSize.ToString(CultureInfo.CurrentCulture), Case.Sensitive);
        _output.WriteLine($"Receipt header {encoded[0].Length} bytes with {name.Length} ASCII name bytes and {overhead} fixed bytes.");
    }

    /// <summary>
    /// Exercises a final parameter vector whose JSON fills two continuations or exceeds them by a byte.
    /// </summary>
    /// <param name="nameLength">The number of ASCII bytes in the script name.</param>
    /// <param name="extra">The number of bytes beyond the second full chunk.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - StageScriptRecords: Only a byte past the last full chunk starts a continuation")]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(17, 0)]
    [InlineData(17, 1)]
    public void StageScriptRecords_FullFinalChunk_ShouldSplitOnlyAtNextByte(int nameLength, int extra)
    {
        // Arrange
        using var storage = SqlStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "receipt");
        var catalog = SqlCatalog.Open(storage);
        string name = new('s', nameLength);
        SqlCatalogScript Create(string type) => new(name, new string('a', 64), 1, 1, 0, 1,
            ["t"], ["t"], [[type]]);
        byte[] probe = Codec.Encode(Create("x"))[^1];
        int payload = ReadChunk(probe, 0).Length;
        int envelope = probe.Length - payload;
        int capacity = SlottedPage.MaxRecordSize - envelope;
        string parameter = new('x', 2 * capacity + extra - (payload - 1));

        // Act
        using var transaction = storage.BeginTransaction();
        var records = catalog.StageScriptRecords(transaction, Create(parameter), []);
        transaction.Commit();
        var loaded = SqlCatalog.Open(storage).Scripts.ShouldHaveSingleItem();

        // Assert
        records.Length.ShouldBe(5 + extra); // Header, claims, targets and two or three parameter chunks.
        for (int i = 0; i < 2; i++)
        {
            records[3 + i].Data.Length.ShouldBe(SlottedPage.MaxRecordSize);
            ReadChunk(records[3 + i].Data, i).Length.ShouldBe(capacity);
        }
        if (extra > 0) { ReadChunk(records[^1].Data, 2).Length.ShouldBe(1); }
        loaded.StatementParameterTypes.ShouldHaveSingleItem().ShouldHaveSingleItem().ShouldBe(parameter);
        _output.WriteLine($"Name {nameLength}, envelope {envelope}, capacity {capacity}, parameter bytes {2 * capacity + extra}, record lengths {string.Join(", ", records.Select(record => record.Data.Length))}.");
    }

    private static byte[] ReadChunk(byte[] record, int ordinal)
    {
        var reader = new DatabaseKeyReader(record);
        reader.ReadInt32().ShouldBe(12);
        reader.Skip();
        reader.Skip();
        reader.ReadInt32().ShouldBe(3);
        reader.ReadInt32().ShouldBe(ordinal);
        byte[] payload = reader.ReadBinary();
        reader.IsAtEnd.ShouldBeTrue();
        return payload;
    }
}
