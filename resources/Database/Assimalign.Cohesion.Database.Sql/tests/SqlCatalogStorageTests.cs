using System.IO;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks physical ownership, stamps and locations at the catalog write boundary.
/// </summary>
public sealed class SqlCatalogStorageTests
{
    /// <summary>
    /// A stale location must leave both owners' records untouched even before rollback.
    /// </summary>
    /// <param name="delete">Delete the foreign record or replace it with an equal-length tuple.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Catalog writes reject a slot belonging to a different owner")]
    [InlineData(true)]
    [InlineData(false)]
    public void Write_WrongPageOwner_ShouldRefuseBeforeChangingEitherRecord(bool delete)
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(data, journal, backup, "catalog-owners");
        const ulong owner = 41;
        const ulong other = 43;
        byte[] first = SqlReclamationRecord.Encode(owner, "dbo", "first");
        byte[] second = SqlReclamationRecord.Encode(other, "dbo", "other");
        first.Length.ShouldBe(second.Length);
        // An unscoped catalog scan would see a duplicate of the second intent.
        byte[] foreign = [.. new byte[SqlTestCatalog.PrefixLength], .. second];
        (PageId PageId, int SlotIndex) source, sibling, target;
        using (var seed = storage.BeginTransaction("SqlCatalog"))
        {
            source = storage.WriteCatalogRecord(seed, null, first);
            sibling = storage.WriteCatalogRecord(seed, null, second);
            // Use a nonzero slot so a hard-coded location in the diagnostic cannot pass.
            var padding = storage.InsertRow(seed, other, [0]);
            target = storage.InsertRow(seed, other, foreign);
            target.SlotIndex.ShouldBeGreaterThan(0);
            storage.DeleteRow(seed, padding.PageId, padding.SlotIndex);
            seed.Commit();
        }

        // Act
        using (var transaction = storage.BeginTransaction("SqlCatalog", (long)owner))
        {
            long lsn = storage.WriteAheadJournal.LastLsn;
            var failure = Should.Throw<StorageCorruptionException>(() =>
            {
                if (delete) { storage.DeleteCatalogRecord(transaction, target.PageId, target.SlotIndex); }
                else { storage.WriteCatalogRecord(transaction, target, first); }
            });

            // Assert before disposing the failed bracket so undo cannot hide a mutation.
            failure.PageId.ShouldBe(target.PageId);
            failure.SlotIndex.ShouldBe(target.SlotIndex);
            failure.Message.ShouldContain($"requires owner 0, but its page belongs to owner {other}.", Case.Sensitive);
            storage.WriteAheadJournal.LastLsn.ShouldBe(lsn);
            CheckRecords(storage);
        }

        using var recovered = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), Copy(backup));
        SqlTestCatalog.Open(recovered).GetPendingTableReclamations().ShouldBe([owner, other], ignoreOrder: true);
        CheckRecords(recovered);

        void CheckRecords(SqlStorage image)
        {
            SqlTestCatalog.Owner(image, target.PageId).ShouldBe(other);
            image.ReadRow(target.PageId, target.SlotIndex).ToArray().ShouldBe(foreign);
            CheckRecord(image, source, first);
            CheckRecord(image, sibling, second);
        }
    }

    /// <summary>
    /// Check each committed image before and after reopening copies of the three streams.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Catalog insertion, in-place update and deletion preserve neighboring records")]
    public void WriteCatalogRecord_InPlaceChangeAndDelete_ShouldPersistAtTheSameSlot()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(data, journal, backup, "catalog-slots");
        byte[] first = SqlReclamationRecord.Encode(41, "dbo", "first");
        byte[] original = SqlReclamationRecord.Encode(42, "dbo", "table1");
        byte[] updated = SqlReclamationRecord.Encode(42, "dbo", "table2");

        // Act
        (PageId PageId, int SlotIndex) neighbor, record;
        using (var insert = storage.BeginTransaction())
        {
            neighbor = storage.WriteCatalogRecord(insert, null, first);
            record = storage.WriteCatalogRecord(insert, null, original);
            insert.Commit();
        }
        record.PageId.ShouldBe(neighbor.PageId);
        record.SlotIndex.ShouldNotBe(neighbor.SlotIndex);
        CheckImages(original);
        using (var update = storage.BeginTransaction())
        {
            storage.WriteCatalogRecord(update, record, updated).ShouldBe(record);
            update.Commit();
        }
        CheckImages(updated);
        using (var delete = storage.BeginTransaction())
        {
            storage.DeleteCatalogRecord(delete, record.PageId, record.SlotIndex);
            delete.Commit();
        }

        // Assert
        CheckImages(null);

        void CheckImages(byte[]? expected)
        {
            using var reopened = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), Copy(backup));
            foreach (var image in new[] { storage, reopened })
            {
                CheckRecord(image, neighbor, first);
                if (expected is null) { SqlTestCatalog.HasRecord(image, record.PageId, record.SlotIndex).ShouldBeFalse(); }
                else { CheckRecord(image, record, expected); }
            }
        }
    }

    /// <summary>
    /// Grow a record beyond the available space even after compaction.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A growing catalog record relocates under the catalog owner")]
    public void WriteCatalogRecord_GrowthBeyondPageCapacity_ShouldRelocateUnderSameOwner()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(data, journal, backup, "catalog-growth");
        const ulong owner = 41;
        byte[] original = SqlReclamationRecord.Encode(owner, "dbo", "small");
        byte[] grown = SqlReclamationRecord.Encode(owner, "dbo", new string('x', SqlTestCatalog.PayloadLimit / 2));
        // The marker keeps the source page allocated so the dead slot can be checked after reopen.
        byte[] marker = new DatabaseKeyWriter().AppendInt32(SqlCatalog.RecordSpaceFormatKind).AppendInt32(SqlRowCodec.RecordSpaceFormatVersion).ToArray();
        (PageId PageId, int SlotIndex) source, replacement, retained;
        using (var seed = storage.BeginTransaction("SqlCatalog", (long)owner))
        {
            source = storage.WriteCatalogRecord(seed, null, original);
            retained = storage.WriteCatalogRecord(seed, null, marker);
            retained.PageId.ShouldBe(source.PageId);
            seed.Commit();
        }
        CheckRecord(storage, source, original);
        using (var transaction = storage.BeginTransaction("SqlCatalog", (long)owner))
        {
            var padding = storage.WriteCatalogRecord(transaction, null, new byte[SqlTestCatalog.PayloadLimit / 2]);
            padding.PageId.ShouldBe(source.PageId);

            // Act
            replacement = storage.WriteCatalogRecord(transaction, source, grown);

            // Assert
            replacement.PageId.ShouldNotBe(source.PageId);
            SqlTestCatalog.HasRecord(storage, source.PageId, source.SlotIndex).ShouldBeFalse();
            CheckRecord(storage, replacement, grown);
            storage.DeleteCatalogRecord(transaction, padding.PageId, padding.SlotIndex);
            transaction.Commit();
        }

        using var recovered = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), Copy(backup));
        SqlTestCatalog.Open(recovered).GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(owner);
        foreach (var image in new[] { storage, recovered })
        {
            CheckRecord(image, retained, marker);
            SqlTestCatalog.HasRecord(image, source.PageId, source.SlotIndex).ShouldBeFalse();
            CheckRecord(image, replacement, grown);
            using var intents = SqlTestCatalog.ScanIntents(image, owner);
            intents.MoveNext().ShouldBeTrue();
            intents.Current.PageId.ShouldBe(replacement.PageId);
            intents.Current.SlotIndex.ShouldBe(replacement.SlotIndex);
            intents.MoveNext().ShouldBeFalse();
        }
    }

    private static void CheckRecord(SqlStorage storage, (PageId PageId, int SlotIndex) location, byte[] expected)
    {
        SqlTestCatalog.Owner(storage, location.PageId).ShouldBe(0UL);
        storage.TryReadRecord(location.PageId, location.SlotIndex, SqlStorage.CatalogOwner, out var bytes).ShouldBeTrue();
        bytes[..SqlTestCatalog.PrefixLength].ToArray().ShouldBe(new byte[SqlTestCatalog.PrefixLength]);
        bytes[SqlTestCatalog.PrefixLength..].ToArray().ShouldBe(expected);
        SqlStorage.CatalogPayload(bytes).ToArray().ShouldBe(expected);
    }

    private static MemoryStream Copy(MemoryStream original)
    {
        var copy = new MemoryStream();
        copy.Write(original.ToArray());
        copy.Position = 0;
        return copy;
    }
}
