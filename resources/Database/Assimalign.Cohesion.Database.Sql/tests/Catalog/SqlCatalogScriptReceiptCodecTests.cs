using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

using Codec = Assimalign.Cohesion.Database.Sql.Catalog.SqlCatalog.ScriptReceiptCodec;

namespace Assimalign.Cohesion.Database.Sql.Catalog.Tests;

public sealed class SqlCatalogScriptReceiptCodecTests
{
    private readonly ITestOutputHelper _output;

    public SqlCatalogScriptReceiptCodecTests(ITestOutputHelper output) => _output = output;

    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - Script receipt lists round trip in bounded kind-12 records")]
    [InlineData(1)]
    [InlineData(79)]
    [InlineData(80)]
    [InlineData(149)]
    [InlineData(1_000)]
    [InlineData(10_000)]
    public void Encode_CompletedPrefix_ShouldRoundTripInLogicalOrder(int completed)
    {
        // Arrange
        var receipt = MixedReceipt(completed);

        // Act
        var records = Codec.Encode(receipt);
        var decoded = Codec.Decode(records);

        // Assert
        AssertEqual(receipt, decoded);
        int section = 0;
        int ordinal = 0;
        for (int index = 0; index < records.Count; index++)
        {
            byte[] record = records[index];
            record.Length.ShouldBeLessThanOrEqualTo(SlottedPage.MaxRecordSize);
            var reader = new DatabaseKeyReader(record);
            reader.ReadInt32().ShouldBe(12);
            reader.ReadString(out _).ShouldBe(receipt.Name);
            reader.ReadString(out _).ShouldBe(receipt.ContentHash);
            int actual = reader.ReadInt32();
            if (index == 0)
            {
                actual.ShouldBe(0);
                record.Length.ShouldBe(125 + receipt.Name.Length);
                continue;
            }
            if (actual != section)
            {
                actual.ShouldBe(++section);
                ordinal = 0;
            }
            reader.ReadInt32().ShouldBe(ordinal++);
            record.Length.ShouldBe(90 + receipt.Name.Length + reader.ReadBinary().Length);
            reader.IsAtEnd.ShouldBeTrue();
        }
        section.ShouldBe(3);
        _output.WriteLine($"{completed} statements, {records.Count} records, {records.Sum(record => record.Length)} bytes.");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - A script before its first statement needs only its header")]
    public void Encode_NoCommittedStatements_ShouldRoundTripTheIdentity()
    {
        // Arrange
        var receipt = new SqlCatalogScript("first", new string('a', 64), 12, 0, 3, 4);

        // Act
        var records = Codec.Encode(receipt);

        // Assert
        records.ShouldHaveSingleItem().Length.ShouldBe(125 + receipt.Name.Length);
        AssertEqual(receipt, Codec.Decode(records));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - A malformed script continuation fails as corrupt catalog data")]
    [InlineData("missing")]
    [InlineData("missing tail")]
    [InlineData("duplicate")]
    [InlineData("reordered")]
    [InlineData("truncated")]
    [InlineData("short payload")]
    [InlineData("wrong length")]
    [InlineData("extra record")]
    [InlineData("trailing bytes")]
    [InlineData("foreign receipt")]
    [InlineData("wrong kind")]
    [InlineData("short header")]
    [InlineData("no header")]
    public void Decode_DamagedRecords_ShouldReportCorruption(string damage)
    {
        // Arrange
        var records = Codec.Encode(MixedReceipt(2_000)).ToList();
        records[1].Length.ShouldBe(SlottedPage.MaxRecordSize);
        records[2].Length.ShouldBe(SlottedPage.MaxRecordSize);
        switch (damage)
        {
            case "missing": records.RemoveAt(1); break;
            case "missing tail": records.RemoveAt(records.Count - 1); break;
            case "duplicate": records.Insert(2, records[1]); break;
            case "reordered": (records[1], records[2]) = (records[2], records[1]); break;
            case "truncated": records[^1] = records[^1][..^1]; break;
            case "short payload": records[1] = [.. records[1][..^3], 0, 0]; break;
            case "wrong length": records[0][^1] ^= 1; break;
            case "extra record": records.Add(records[^1]); break;
            case "trailing bytes": records[^1] = [.. records[^1], 0]; break;
            case "foreign receipt": records[1] = Codec.Encode(MixedReceipt(2_000, "Batch"))[1]; break;
            case "wrong kind": records[1][4] = 13; break;
            case "short header": records[0] = records[0][..^1]; break;
            case "no header": records.Clear(); break;
        }

        // Act
        var failure = Should.Throw<SqlCatalogException>(() => Codec.Decode(records));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS06059");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        failure.Message.ShouldNotContain("CS06059:", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - The statement or parameter list fills a continuation then grows by one entry")]
    [InlineData(false)]
    [InlineData(true)]
    public void Encode_LargestSingleRecordLists_ShouldPreserveEveryEntry(bool parameters)
    {
        // Arrange
        int section = parameters ? 3 : 2;
        int low = 1;
        int high = SlottedPage.MaxRecordSize;
        while (low + 1 < high)
        {
            int middle = (low + high) / 2;
            if (Parts(middle) == 1) { low = middle; }
            else { high = middle; }
        }

        // Act / Assert
        Parts(low).ShouldBe(1);
        Parts(high).ShouldBe(2);
        foreach (int length in new[] { low, high })
        {
            var receipt = Create(length);
            AssertEqual(receipt, Codec.Decode(Codec.Encode(receipt)));
        }

        int Parts(int entries) => Codec.Encode(Create(entries)).Count(record => Codec.Key(record).Section == section);

        SqlCatalogScript Create(int length)
        {
            int count = parameters ? 1 : length;
            return new SqlCatalogScript("s", new string('a', 64), count, count, 0, 0,
                statementObjects: Enumerable.Repeat(string.Empty, count).ToArray(),
                statementParameterTypes: parameters ? [Enumerable.Repeat("x", length).ToArray()] : null);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - A single target and parameter vector may span multiple records")]
    public void Encode_OversizedValues_ShouldPreserveQuotedAndUnicodeNames()
    {
        // Arrange
        string name = new string('x', SlottedPage.MaxRecordSize * 2) + "\\\"雪";
        var receipt = new SqlCatalogScript("é\0script", new string('B', 64), 1, 1, 0, ulong.MaxValue,
            [name], [name], [[name, "\"X\"", "x"]]);

        // Act
        var records = Codec.Encode(receipt);

        // Assert
        records.Count.ShouldBeGreaterThan(9);
        records.ShouldAllBe(record => record.Length <= SlottedPage.MaxRecordSize);
        AssertEqual(receipt, Codec.Decode(records));
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - Extending a prefix preserves earlier full continuations of every list")]
    public void Encode_LongerPrefix_ShouldKeepExistingNonTailRecords()
    {
        // Arrange
        var before = Codec.Encode(MixedReceipt(1_000));
        var after = Codec.Encode(MixedReceipt(1_003));

        // Act
        var prior = before.Skip(1).GroupBy(Section).ToArray();
        var current = after.Skip(1).GroupBy(Section).ToDictionary(group => group.Key, group => group.ToArray());

        // Assert
        prior.Length.ShouldBe(3);
        foreach (var group in prior)
        {
            group.Count().ShouldBeGreaterThan(1);
            int index = 0;
            foreach (var record in group.SkipLast(1))
            {
                record.ShouldBe(current[group.Key][index++]);
            }
        }

        static int Section(byte[] record)
        {
            var reader = new DatabaseKeyReader(record);
            reader.Skip();
            reader.Skip();
            reader.Skip();
            return reader.ReadInt32();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - Interleaved and relocated receipts are grouped by exact script name")]
    public void Open_ReversePhysicalOrder_ShouldReassembleBothLogicalChains()
    {
        // Arrange
        using var storage = SqlStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "script-order");
        var left = MixedReceipt(1_000, "load");
        var right = MixedReceipt(1_000, "Load");
        var a = Codec.Encode(left);
        var b = Codec.Encode(right);
        using var transaction = storage.BeginTransaction();
        for (int i = a.Count - 1; i >= 0; i--)
        {
            storage.InsertRow(transaction, a[i]);
            storage.InsertRow(transaction, b[i]);
        }
        transaction.Commit();

        // Act
        var scripts = SqlCatalog.Open(storage).Scripts;

        // Assert
        scripts.Count.ShouldBe(2);
        AssertEqual(left, scripts.Single(receipt => receipt.Name == left.Name));
        AssertEqual(right, scripts.Single(receipt => receipt.Name == right.Name));
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - Rewriting a list removes stale continuations and keeps stable chunks in place")]
    public void StageScriptRecords_GrowingThenShrinking_ShouldReplaceOnlyChangedParts()
    {
        // Arrange. Exercise the physical writer independently of the forward-only publication gate.
        using var storage = SqlStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "script-rewrite");
        var catalog = SqlCatalog.Open(storage);
        SqlCatalog.ScriptRecord[] previous = [];

        // Act
        foreach (int count in new[] { 1_000, 1_500, 20, 0, 2_000 })
        {
            var receipt = MixedReceipt(count);
            using var transaction = storage.BeginTransaction();
            var next = catalog.StageScriptRecords(transaction, receipt, previous);
            transaction.Commit();

            // Assert
            if (count == 1_500)
            {
                var unchanged = previous[1];
                unchanged.Data.Length.ShouldBe(SlottedPage.MaxRecordSize);
                next[1].Location.ShouldBe(unchanged.Location);
                next[1].Data.ShouldBeSameAs(unchanged.Data);
            }
            AssertEqual(receipt, SqlCatalog.Open(storage).Scripts.ShouldHaveSingleItem());
            next.Length.ShouldBe(Codec.Encode(receipt).Count);
            previous = next;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - Open rejects corrupt script record sets with the page and slot")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("orphan")]
    [InlineData("truncated")]
    [InlineData("foreign")]
    [InlineData("ordinal")]
    [InlineData("duplicate header")]
    public void Open_BrokenChain_ShouldReportStorageCorruption(string damage)
    {
        // Arrange
        using var storage = SqlStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "script-chain");
        var records = Codec.Encode(MixedReceipt(1_000)).ToList();
        switch (damage)
        {
            case "missing": records.RemoveAt(1); break;
            case "duplicate": records.Add(records[1]); break;
            case "orphan": records.RemoveAt(0); break;
            case "truncated": records[2] = records[2][..^1]; break;
            case "foreign": records[2] = Codec.Encode(MixedReceipt(1_000, "other"))[2]; break;
            case "ordinal": records[1] = records[2]; break;
            case "duplicate header": records.Add(records[0]); break;
        }
        using var transaction = storage.BeginTransaction();
        var locations = records.Select(record => storage.InsertRow(transaction, record)).ToArray();
        transaction.Commit();

        // Act
        var failure = Should.Throw<SqlCatalogException>(() => SqlCatalog.Open(storage));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06059");
        var corruption = failure.InnerException.ShouldBeOfType<StorageCorruptionException>();
        locations.ShouldContain(location => location.PageId == corruption.PageId && location.SlotIndex == corruption.SlotIndex);
        if (damage == "truncated")
        {
            corruption.PageId.ShouldBe(locations[2].PageId);
            corruption.SlotIndex.ShouldBe(locations[2].SlotIndex);
        }
    }

    private static SqlCatalogScript MixedReceipt(int completed, string name = "batch")
    {
        var objects = new List<string>();
        var targets = new string[completed];
        var parameters = new IReadOnlyList<string>[completed];
        for (int i = 0; i < completed; i++)
        {
            parameters[i] = [];
            if (i % 3 == 0)
            {
                targets[i] = SqlObjectIdentity.Table("dbo", $"table_{i:D5}");
                objects.Add(targets[i]);
            }
            else if (i % 3 == 1)
            {
                targets[i] = $"F:\"function_{i:D5}\"(4,4)";
                parameters[i] = ["INTEGER", "\"custom.domain\""];
            }
            else { targets[i] = string.Empty; }
        }
        return new SqlCatalogScript(name, new string('a', 64), 10_000, completed, 7, (ulong)completed + 7,
            objects, targets, parameters);
    }

    private static void AssertEqual(SqlCatalogScript expected, SqlCatalogScript actual)
    {
        actual.Name.ShouldBe(expected.Name);
        actual.ContentHash.ShouldBe(expected.ContentHash);
        actual.StatementCount.ShouldBe(expected.StatementCount);
        actual.CompletedStatements.ShouldBe(expected.CompletedStatements);
        actual.BaseGeneration.ShouldBe(expected.BaseGeneration);
        actual.Generation.ShouldBe(expected.Generation);
        actual.Objects.ShouldBe(expected.Objects);
        actual.StatementObjects.ShouldBe(expected.StatementObjects);
        actual.StatementParameterTypes.Count.ShouldBe(expected.StatementParameterTypes.Count);
        for (int i = 0; i < expected.StatementParameterTypes.Count; i++)
        {
            actual.StatementParameterTypes[i].ShouldBe(expected.StatementParameterTypes[i]);
        }
    }
}
