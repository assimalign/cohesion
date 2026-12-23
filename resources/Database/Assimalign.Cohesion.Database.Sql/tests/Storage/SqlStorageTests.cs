using System;
using System.IO;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Storage.Tests;

/// <summary>
/// Exercises SQL row access through explicit storage transactions.
/// </summary>
public class SqlStorageTests
{
    /// <summary>
    /// Helper to create a new SqlStorage backed by three in-memory streams.
    /// </summary>
    private static SqlStorage CreateInMemory(string name)
    {
        return SqlStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), name);
    }

    private static (PageId PageId, int SlotIndex) Insert(SqlStorage storage, ReadOnlySpan<byte> row)
    {
        using var transaction = storage.BeginTransaction();
        var location = storage.InsertRow(transaction, 1, row);
        transaction.Commit();
        return location;
    }

    /// <summary>
    /// A rejected row write must leave the catalog page intact even before rollback.
    /// </summary>
    /// <param name="operation">The public row member to call.</param>
    [Theory(DisplayName = "Cohesion Test [SqlStorage] - Row writes reject the catalog owner before modifying a page")]
    [InlineData(nameof(SqlStorage.InsertRow))]
    [InlineData(nameof(SqlStorage.UpdateRow))]
    [InlineData(nameof(SqlStorage.DeleteRow))]
    public void RowWrite_CatalogOwner_ShouldRejectWithoutChangingPage(string operation)
    {
        // Arrange
        using var storage = CreateInMemory("reserved");
        (PageId PageId, int SlotIndex) location;
        using (var seed = storage.BeginTransaction())
        {
            location = storage.WriteCatalogRecord(seed, null, [1, 2, 3]);
            seed.Commit();
        }
        byte[] before;
        using (var page = storage.PageManager.GetPage(location.PageId)) { before = page.Page.AsSpan().ToArray(); }
        using var transaction = storage.BeginTransaction();
        var count = storage.PageManager.PageCount;
        long lsn = storage.WriteAheadJournal.LastLsn;

        // Act
        var error = Should.Throw<ArgumentException>(() =>
        {
            switch (operation)
            {
                case nameof(SqlStorage.InsertRow): storage.InsertRow(transaction, 0, [4, 5, 6]); break;
                case nameof(SqlStorage.UpdateRow): storage.UpdateRow(transaction, location.PageId, location.SlotIndex, [4, 5, 6]); break;
                case nameof(SqlStorage.DeleteRow): storage.DeleteRow(transaction, location.PageId, location.SlotIndex); break;
            }
        });

        // Assert
        error.ParamName.ShouldBe(operation == nameof(SqlStorage.InsertRow) ? "ownerId" : "pageId");
        error.Message.ShouldContain("reserved for SQL catalog records", Case.Sensitive);
        storage.WriteAheadJournal.LastLsn.ShouldBe(lsn);
        storage.PageManager.PageCount.ShouldBe(count);
        // The refused bracket is still active. A second writer could not take
        // this page if the row mutation had acquired its write lock.
        using var probe = storage.BeginTransaction();
        using var current = storage.OpenPageForWrite(probe, location.PageId);
        current.Page.AsSpan().ToArray().ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - Create: Should initialize new storage")]
    public void Create_ShouldInitializeNewStorage()
    {
        using var storage = CreateInMemory("users");

        storage.Id.ShouldNotBe(default);
        storage.Model.ShouldBe(StorageModel.Sql);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - Create: Should accept StorageStream")]
    public void Create_ShouldAcceptStorageStream()
    {
        using var data = StorageStream.FromInMemory();
        using var journal = StorageStream.FromInMemory();
        using var backup = StorageStream.FromInMemory();
        using var storage = SqlStorage.Create(data, journal, backup, "users");

        storage.Id.ShouldNotBe(default);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - InsertRow: Should return valid page and slot")]
    public void InsertRow_ShouldReturnValidPageAndSlot()
    {
        using var storage = CreateInMemory("users");

        var row = new byte[68];
        BitConverter.TryWriteBytes(row, 1);
        Encoding.UTF8.GetBytes("Alice").CopyTo(row.AsSpan(4));

        var (pageId, slotIndex) = Insert(storage, row);

        ((long)pageId).ShouldBeGreaterThanOrEqualTo(1);
        slotIndex.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - ReadRow: Should return inserted data")]
    public void ReadRow_ShouldReturnInsertedData()
    {
        using var storage = CreateInMemory("users");

        var original = new byte[68];
        BitConverter.TryWriteBytes(original, 42);
        Encoding.UTF8.GetBytes("Alice").CopyTo(original.AsSpan(4));

        var (pageId, slotIndex) = Insert(storage, original);
        var result = storage.ReadRow(pageId, slotIndex);

        result.ToArray().ShouldBe(original);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - InsertRow: Multiple inserts should produce sequential slots")]
    public void InsertRow_MultipleInserts_ShouldProduceSequentialSlots()
    {
        using var storage = CreateInMemory("users");

        byte[] MakeRow(int id)
        {
            var row = new byte[32];
            BitConverter.TryWriteBytes(row, id);
            return row;
        }

        var (page1, slot1) = Insert(storage, MakeRow(1));
        var (page2, slot2) = Insert(storage, MakeRow(2));
        var (page3, slot3) = Insert(storage, MakeRow(3));

        slot1.ShouldBe(0);
        slot2.ShouldBe(1);
        slot3.ShouldBe(2);
        page2.ShouldBe(page1);
        page3.ShouldBe(page2);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - ReadRow: Should preserve column values through roundtrip")]
    public void ReadRow_ShouldPreserveColumnValues()
    {
        using var storage = CreateInMemory("products");

        // Row layout: int32 Id (4 bytes) + double Price (8 bytes)
        var row = new byte[12];
        BitConverter.TryWriteBytes(row.AsSpan(0), 99);
        BitConverter.TryWriteBytes(row.AsSpan(4), 19.95);

        var (pageId, slotIndex) = Insert(storage, row);
        var result = storage.ReadRow(pageId, slotIndex);

        BitConverter.ToInt32(result.Span).ShouldBe(99);
        BitConverter.ToDouble(result.Span.Slice(4)).ShouldBe(19.95);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - UpdateRow: Should overwrite existing data")]
    public void UpdateRow_ShouldOverwriteExistingData()
    {
        using var storage = CreateInMemory("users");

        var original = new byte[32];
        BitConverter.TryWriteBytes(original, 1);
        var (pageId, slotIndex) = Insert(storage, original);

        var updated = new byte[32];
        BitConverter.TryWriteBytes(updated, 999);
        using (var transaction = storage.BeginTransaction())
        {
            storage.UpdateRow(transaction, pageId, slotIndex, updated);
            transaction.Commit();
        }

        var result = storage.ReadRow(pageId, slotIndex);
        BitConverter.ToInt32(result.Span).ShouldBe(999);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - DeleteRow: Should prevent reading deleted record")]
    public void DeleteRow_ShouldPreventReadingDeletedRecord()
    {
        using var storage = CreateInMemory("users");

        var row = new byte[16];
        BitConverter.TryWriteBytes(row, 1);

        var (pageId, slotIndex) = Insert(storage, row);
        using (var transaction = storage.BeginTransaction())
        {
            storage.DeleteRow(transaction, pageId, slotIndex);
            transaction.Commit();
        }

        Should.Throw<Exception>(() => storage.ReadRow(pageId, slotIndex));
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - FlushChanges: Should not throw")]
    public void FlushChanges_ShouldNotThrow()
    {
        using var storage = CreateInMemory("users");

        Insert(storage, new byte[16]);
        storage.FlushChanges();
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - Open: Should reopen and read persisted data")]
    public void Open_ShouldReopenAndReadPersistedData()
    {
        // Use a shared MemoryStream for data so we can reopen it.
        // The journal/backup get fresh streams each time because their content
        // is not needed across close/reopen for basic record reading.
        var dataBytes = new MemoryStream();
        PageId savedPageId;
        int savedSlot;

        var original = new byte[32];
        BitConverter.TryWriteBytes(original, 42);
        Encoding.UTF8.GetBytes("Persisted").CopyTo(original.AsSpan(4));

        using (var storage = SqlStorage.Create(
            new StorageStream(dataBytes),
            StorageStream.FromInMemory(),
            StorageStream.FromInMemory(),
            "persist-test"))
        {
            (savedPageId, savedSlot) = Insert(storage, original);
        }

        // dataBytes is disposed by StorageStream, so capture the buffer before dispose
        // Instead, use a non-disposing pattern: wrap with leaveOpen-like behavior
        // Actually, StorageStream disposes the inner stream. Let's use the buffer approach.
        // We need a different approach: create both streams fresh.

        // Better approach: write to a byte array, then reopen
        var dataBuffer = dataBytes.ToArray();

        using (var storage = SqlStorage.Open(
            new StorageStream(new MemoryStream(dataBuffer)),
            StorageStream.FromInMemory(),
            StorageStream.FromInMemory()))
        {
            var result = storage.ReadRow(savedPageId, savedSlot);
            result.ToArray().ShouldBe(original);
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - Open: Should reopen from raw Stream overload")]
    public void Open_ShouldReopenFromRawStream()
    {
        var dataStream = new MemoryStream();
        PageId savedPageId;
        int savedSlot;

        var original = new byte[20];
        BitConverter.TryWriteBytes(original, 7);

        using (var storage = SqlStorage.Create(
            new StorageStream(dataStream),
            StorageStream.FromInMemory(),
            StorageStream.FromInMemory(),
            "raw-test"))
        {
            (savedPageId, savedSlot) = Insert(storage, original);
        }

        var dataBuffer = dataStream.ToArray();

        using (var storage = SqlStorage.Open(
            new MemoryStream(dataBuffer),
            new MemoryStream(),
            new MemoryStream()))
        {
            var result = storage.ReadRow(savedPageId, savedSlot);
            result.ToArray().ShouldBe(original);
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - GetUnitIterator: Should iterate all living rows")]
    public void GetUnitIterator_ShouldIterateAllLivingRows()
    {
        using var storage = CreateInMemory("iter-test");

        byte[] MakeRow(int id)
        {
            var row = new byte[8];
            BitConverter.TryWriteBytes(row, id);
            return row;
        }

        Insert(storage, MakeRow(1));
        var (page2, slot2) = Insert(storage, MakeRow(2));
        Insert(storage, MakeRow(3));

        // Delete the second row
        using (var transaction = storage.BeginTransaction())
        {
            storage.DeleteRow(transaction, page2, slot2);
            transaction.Commit();
        }

        var ids = new System.Collections.Generic.List<int>();
        using var iterator = storage.GetUnitIterator(1);
        while (iterator.MoveNext())
        {
            ids.Add(BitConverter.ToInt32(iterator.Current.Data.Span));
        }

        ids.Count.ShouldBe(2);
        ids[0].ShouldBe(1);
        ids[1].ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - InsertRow: Large rows should span multiple pages")]
    public void InsertRow_LargeRows_ShouldSpanMultiplePages()
    {
        using var storage = CreateInMemory("large-test");

        var bigRow1 = new byte[4000];
        var bigRow2 = new byte[4000];
        var bigRow3 = new byte[4000];

        Random.Shared.NextBytes(bigRow1);
        Random.Shared.NextBytes(bigRow2);
        Random.Shared.NextBytes(bigRow3);

        var (page1, _) = Insert(storage, bigRow1);
        var (page2, _) = Insert(storage, bigRow2);
        var (page3, _) = Insert(storage, bigRow3);

        ((long)page3).ShouldBeGreaterThan((long)page1, "Large rows should cause page overflow.");

        var result1 = storage.ReadRow(page1, 0);
        result1.ToArray().ShouldBe(bigRow1);
    }

    [Fact(DisplayName = "Cohesion Test [SqlStorage] - Dispose: Should be idempotent")]
    public void Dispose_ShouldBeIdempotent()
    {
        var storage = SqlStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "dispose-test");
        Insert(storage, new byte[8]);
        storage.Dispose();
        storage.Dispose(); // Should not throw
    }
}
