using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog.Tests;

/// <summary>
/// Checks that corruption reports identify the damaged catalog slot.
/// </summary>
public sealed class SqlCatalogDecodeLocationTests
{
    /// <summary>
    /// A stamp must have its full length and contain only zero bytes.
    /// </summary>
    /// <param name="alteredByte">The byte to change, or minus one to shorten the record.</param>
    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - Open: an invalid stamp identifies its page and slot")]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(15)]
    public void Open_InvalidCatalogStamp_ShouldReportItsLocation(int alteredByte)
    {
        // Arrange
        using var storage = SqlTestCatalog.CreateStorage("stamp");
        SqlTestCatalog.Insert(storage, SqlReclamationRecord.Encode(1, "dbo", "t"));
        var location = SqlTestCatalog.Insert(storage, SqlReclamationRecord.Encode(2, "dbo", "u"));
        location.SlotIndex.ShouldBeGreaterThan(0);
        storage.TryReadRecord(location.PageId, location.SlotIndex, SqlStorage.CatalogOwner, out var record).ShouldBeTrue();
        byte[] bytes = record.ToArray();
        if (alteredByte < 0) { bytes = bytes[..(SqlTestCatalog.PrefixLength - 1)]; }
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
        var failure = Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06059");
        var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
        corruption.PageId.ShouldBe(location.PageId);
        corruption.SlotIndex.ShouldBe(location.SlotIndex);
        corruption.Message.ShouldContain("16 zero bytes", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - Load: confirmed malformed metadata reports page and slot (#1372)")]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_MalformedRecord_ShouldRetainCatalogErrorAndReportLocation(bool truncated)
    {
        using var storage = SqlTestCatalog.CreateStorage("decode");
        var bytes = truncated ? new byte[] { 255 } : new DatabaseKeyWriter().AppendInt32(255).ToArray();
        using var bracket = storage.BeginTransaction();
        var location = SqlTestCatalog.Insert(storage, bracket, bytes);
        bracket.Commit();

        var failure = Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage));
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS06059" && diagnostic.Severity == DiagnosticSeverity.Error);
        var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
        corruption.PageId.ShouldBe(location.PageId);
        corruption.SlotIndex.ShouldBe(location.SlotIndex);
        corruption.InnerException.ShouldNotBeNull();
        failure.Message.ShouldContain($"page {(long)location.PageId}", Case.Sensitive);
        failure.Message.ShouldContain($"slot {location.SlotIndex}", Case.Sensitive);

        using var repair = storage.BeginTransaction();
        SqlTestCatalog.Delete(storage, repair, location.PageId, location.SlotIndex);
        repair.Commit();
        Should.NotThrow(() => SqlTestCatalog.Open(storage));
    }
}
