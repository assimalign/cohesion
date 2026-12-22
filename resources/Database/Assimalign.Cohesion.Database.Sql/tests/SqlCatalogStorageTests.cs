using System.IO;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks physical ownership at the catalog's write boundary.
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
        using var storage = SqlStorage.Create(data, journal, backup, "catalog-owners");
        var adapter = new SqlCatalogStorage(storage);
        const ulong owner = 41;
        const ulong other = 43;
        byte[] first = SqlReclamationRecord.Encode(owner, "dbo", "first");
        byte[] second = SqlReclamationRecord.Encode(other, "dbo", "other");
        first.Length.ShouldBe(second.Length);
        (PageId PageId, int SlotIndex) source, target;
        using (var seed = adapter.BeginTransaction("SqlCatalog"))
        {
            source = adapter.Insert(seed, owner, first);
            // Use a nonzero slot so a hard-coded location in the diagnostic cannot pass.
            var padding = adapter.Insert(seed, other, new byte[1]);
            target = adapter.Insert(seed, other, second);
            target.SlotIndex.ShouldBeGreaterThan(0);
            adapter.Delete(seed, other, padding.PageId, padding.SlotIndex);
            seed.Commit();
        }

        // Act
        using (var transaction = adapter.BeginTransaction("SqlCatalog", (long)owner))
        {
            long lsn = adapter.LastLsn;
            var failure = Should.Throw<StorageCorruptionException>(() =>
            {
                if (delete) { adapter.Delete(transaction, owner, target.PageId, target.SlotIndex); }
                else { adapter.Upsert(transaction, owner, target, first); }
            });

            // Assert before disposing the failed bracket so undo cannot hide a mutation.
            failure.PageId.ShouldBe(target.PageId);
            failure.SlotIndex.ShouldBe(target.SlotIndex);
            failure.Message.ShouldContain($"requires owner {owner}, but its page belongs to owner {other}.", Case.Sensitive);
            adapter.LastLsn.ShouldBe(lsn);
            storage.ReadRow(target.PageId, target.SlotIndex).ToArray().ShouldBe(second);
            storage.ReadRow(source.PageId, source.SlotIndex).ToArray().ShouldBe(first);
        }

        using var recovered = SqlStorage.Open(Copy(data), Copy(journal), Copy(backup));
        SqlCatalog.Open(recovered).GetPendingTableReclamations().ShouldBe([owner, other], ignoreOrder: true);
        recovered.ReadRow(source.PageId, source.SlotIndex).ToArray().ShouldBe(first);
        recovered.ReadRow(target.PageId, target.SlotIndex).ToArray().ShouldBe(second);
    }

    /// <summary>
    /// Grow a record beyond the available space even after compaction.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Upsert relocates a growing catalog record under its original owner")]
    public void Upsert_GrowthBeyondPageCapacity_ShouldRelocateUnderSameOwner()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        using var storage = SqlStorage.Create(data, journal, backup, "catalog-growth");
        var adapter = new SqlCatalogStorage(storage);
        const ulong owner = 41;
        byte[] original = SqlReclamationRecord.Encode(owner, "dbo", "small");
        byte[] grown = SqlReclamationRecord.Encode(owner, "dbo", new string('x', SlottedPage.MaxRecordSize / 2));
        (PageId PageId, int SlotIndex) source, replacement;
        using (var seed = adapter.BeginTransaction("SqlCatalog", (long)owner))
        {
            source = adapter.Insert(seed, owner, original);
            seed.Commit();
        }

        using (var transaction = adapter.BeginTransaction("SqlCatalog", (long)owner))
        {
            // Keep the source page allocated through relocation. Only the replacement survives commit.
            var padding = adapter.Insert(transaction, owner, new byte[SlottedPage.MaxRecordSize / 2]);
            padding.PageId.ShouldBe(source.PageId);

            // Act
            replacement = adapter.Upsert(transaction, owner, source, grown);

            // Assert
            replacement.PageId.ShouldNotBe(source.PageId);
            storage.TryReadRecord(source.PageId, source.SlotIndex, out _).ShouldBeFalse();
            storage.PageManager.GetPageOwner(replacement.PageId).ShouldBe(owner);
            adapter.Delete(transaction, owner, padding.PageId, padding.SlotIndex);
            transaction.Commit();
        }

        using var recovered = SqlStorage.Open(Copy(data), Copy(journal), Copy(backup));
        SqlCatalog.Open(recovered).GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(owner);
        recovered.GetOwnerPages(owner).ShouldHaveSingleItem().ShouldBe(replacement.PageId);
        recovered.ReadRow(replacement.PageId, replacement.SlotIndex).ToArray().ShouldBe(grown);
    }

    private static MemoryStream Copy(MemoryStream original)
    {
        var copy = new MemoryStream();
        copy.Write(original.ToArray());
        copy.Position = 0;
        return copy;
    }
}
