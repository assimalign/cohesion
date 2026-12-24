using System;
using System.IO;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Catalog.Tests;

public sealed class KeyValueCatalogDecodeLocationTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Load: confirmed malformed metadata reports page and slot (#1372)")]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_MalformedRecord_ShouldRetainCatalogErrorAndReportLocation(bool truncated)
    {
        if (!truncated)
        {
            var registration = new DatabaseKeyWriter().AppendInt32(1).AppendInt32(1)
                .AppendInt64(2).AppendString("key", Collation.Binary).AppendInt8((sbyte)Indexing.IndexKind.BTree)
                .AppendBoolean(true).AppendInt64(7).ToArray();
            registration[registration.AsSpan().IndexOf("key"u8)] = 0x80;
            CheckMalformedRecord(registration, invalidUtf8: true);
        }
        CheckMalformedRecord(truncated ? [255] : new DatabaseKeyWriter().AppendInt32(255).ToArray());
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: short and nonzero stamp prefixes are corrupt before payload decoding")]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(15)]
    public void Open_InvalidCatalogStamp_ShouldReportItsLocation(int alteredByte)
    {
        // Arrange
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "decode");
        byte[] marker = new DatabaseKeyWriter().AppendInt32(2).AppendInt32(5).ToArray();
        var location = KeyValueCatalog.CommitRecord(storage, null, marker, CancellationToken.None);
        byte[] bytes = storage.ReadEntry(location.PageId, location.SlotIndex).ToArray();
        if (alteredByte < 0) { bytes = marker; }
        else { bytes[alteredByte] = 1; }
        using (var bracket = storage.BeginTransaction())
        {
            using (var page = storage.OpenPageForWrite(bracket, location.PageId))
            {
                new SlottedPage(page.Page).UpdateSlot(location.SlotIndex, bytes);
                page.MarkDirty();
            }
            bracket.Commit();
        }

        // Act
        var failure = Should.Throw<KeyValueCatalogException>(() => KeyValueCatalog.Open(storage));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06105");
        var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
        corruption.PageId.ShouldBe(location.PageId);
        corruption.SlotIndex.ShouldBe(location.SlotIndex);
        corruption.Message.ShouldContain("16 zero bytes", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Marker corruption names the duplicate or trailing bytes at the offending slot")]
    [InlineData(true, "Duplicate catalog record of kind 2.")]
    [InlineData(false, "Catalog record of kind 2 contains trailing bytes.")]
    public void Open_DuplicateOrTrailingMarker_ShouldIdentifyFaultAndLocation(bool duplicate, string message)
    {
        // Arrange
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "decode");
        byte[] marker = new DatabaseKeyWriter().AppendInt32(2).AppendInt32(5).ToArray();
        if (duplicate) { KeyValueCatalog.CommitRecord(storage, null, marker, CancellationToken.None); }
        else { marker = [.. marker, 1]; }
        var location = KeyValueCatalog.CommitRecord(storage, null, marker, CancellationToken.None);

        // Act
        var failure = Should.Throw<KeyValueCatalogException>(() => KeyValueCatalog.Open(storage));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CV06105");
        diagnostic.Message.ShouldNotBeNull().ShouldContain(message, Case.Sensitive);
        var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
        corruption.PageId.ShouldBe(location.PageId);
        corruption.SlotIndex.ShouldBe(location.SlotIndex);
    }

    private static void CheckMalformedRecord(byte[] bytes, bool invalidUtf8 = false)
    {
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "decode");
        var location = KeyValueCatalog.CommitRecord(storage, null, bytes, CancellationToken.None);

        var failure = Should.Throw<KeyValueCatalogException>(() => KeyValueCatalog.Open(storage));
        var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
        corruption.PageId.ShouldBe(location.PageId);
        corruption.SlotIndex.ShouldBe(location.SlotIndex);
        corruption.InnerException.ShouldNotBeNull();
        if (invalidUtf8)
        {
            corruption.Code.ShouldBe("CK06003");
            corruption.InnerException.ShouldBeOfType<DatabaseTypeException>().Message.ShouldStartWith("CK02016:", Case.Sensitive);
        }
        failure.Diagnostics.Count.ShouldBe(1);
        var diagnostic = failure.Diagnostics[0];
        diagnostic.Code.ShouldBe("CV06105");
        diagnostic.Message.ShouldBe(failure.Message);
        diagnostic.Severity.ShouldBe(Assimalign.Cohesion.Database.Types.DiagnosticSeverity.Error);
        diagnostic.Start.ShouldBeNull();
        diagnostic.End.ShouldBeNull();
        failure.Message.ShouldContain($"page {(long)location.PageId}", Case.Sensitive);
        failure.Message.ShouldContain($"slot {location.SlotIndex}", Case.Sensitive);

        using var repair = storage.BeginTransaction();
        using (var page = storage.OpenPageForWrite(repair, location.PageId))
        {
            new SlottedPage(page.Page).DeleteSlot(location.SlotIndex);
            page.MarkDirty();
        }
        repair.Commit();
        Should.NotThrow(() => KeyValueCatalog.Open(storage));
    }
}
