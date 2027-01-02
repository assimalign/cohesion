using System;
using System.IO;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Documents.Storage.Tests;

public class DocumentStorageTests
{
    /// <summary>
    /// Helper to create a new DocumentStorage backed by three in-memory streams.
    /// </summary>
    private static DocumentStorage CreateInMemory(string name)
    {
        return DocumentStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), name);
    }

    private static (PageId PageId, int SlotIndex) Insert(DocumentStorage storage, ReadOnlySpan<byte> data)
    {
        using var transaction = storage.BeginTransaction();
        var location = storage.InsertEntry(transaction, data);
        transaction.Commit();
        return location;
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - Create: Should initialize new storage")]
    public void Create_ShouldInitializeNewStorage()
    {
        using var storage = CreateInMemory("test-docs");

        storage.Id.ShouldNotBe(default);
        storage.Model.ShouldBe(StorageModel.Document);
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - Create: Should accept StorageStream")]
    public void Create_ShouldAcceptStorageStream()
    {
        using var data = StorageStream.FromInMemory();
        using var journal = StorageStream.FromInMemory();
        using var backup = StorageStream.FromInMemory();
        using var storage = DocumentStorage.Create(data, journal, backup, "test-docs");

        storage.Id.ShouldNotBe(default);
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - InsertEntry: Should return valid page and slot")]
    public void InsertEntry_ShouldReturnValidPageAndSlot()
    {
        using var storage = CreateInMemory("test-docs");

        var data = CreateTuplePayload(1, "Alice");
        var (pageId, slotIndex) = Insert(storage, data);

        ((long)pageId).ShouldBeGreaterThanOrEqualTo(1L);
        slotIndex.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - ReadEntry: Should return inserted data")]
    public void ReadEntry_ShouldReturnInsertedData()
    {
        using var storage = CreateInMemory("test-docs");

        var original = CreateTuplePayload(1, "Alice");
        var (pageId, slotIndex) = Insert(storage, original);

        var result = storage.ReadEntry(pageId, slotIndex);
        var tuple = StorageTuple.FromBytes(result.Span);

        tuple.TryGetField("id", out var idField).ShouldBeTrue();
        BitConverter.ToInt32(idField.Value.Span).ShouldBe(1);

        tuple.TryGetField("name", out var nameField).ShouldBeTrue();
        nameField.Value.ToStringValue().ShouldBe("Alice");

        result.ToArray().ShouldBe(original);
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - InsertEntry: Multiple inserts should produce sequential slots")]
    public void InsertEntry_MultipleInserts_ShouldProduceSequentialSlots()
    {
        using var storage = CreateInMemory("test-docs");

        var (page1, slot1) = Insert(storage, CreateTuplePayload(1, "A"));
        var (page2, slot2) = Insert(storage, CreateTuplePayload(2, "B"));
        var (page3, slot3) = Insert(storage, CreateTuplePayload(3, "C"));

        slot1.ShouldBe(0);
        slot2.ShouldBe(1);
        slot3.ShouldBe(2);
        page2.ShouldBe(page1);
        page3.ShouldBe(page2);
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - UpdateEntry: Should overwrite existing data")]
    public void UpdateEntry_ShouldOverwriteExistingData()
    {
        using var storage = CreateInMemory("test-docs");

        var original = CreateTuplePayload(1, "Alice");
        var (pageId, slotIndex) = Insert(storage, original);

        var updated = CreateTuplePayload(1, "Bob");
        using (var transaction = storage.BeginTransaction())
        {
            storage.UpdateEntry(transaction, pageId, slotIndex, updated);
            transaction.Commit();
        }

        var result = storage.ReadEntry(pageId, slotIndex);
        var tuple = StorageTuple.FromBytes(result.Span);
        tuple.TryGetField("name", out var nameField).ShouldBeTrue();
        nameField.Value.ToStringValue().ShouldBe("Bob");
        result.ToArray().ShouldBe(updated);
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - DeleteEntry: Should prevent reading deleted record")]
    public void DeleteEntry_ShouldPreventReadingDeletedRecord()
    {
        using var storage = CreateInMemory("test-docs");

        var (pageId, slotIndex) = Insert(storage, CreateTuplePayload(1, "Alice"));
        using (var transaction = storage.BeginTransaction())
        {
            storage.DeleteEntry(transaction, pageId, slotIndex);
            transaction.Commit();
        }

        Should.Throw<Exception>(() => storage.ReadEntry(pageId, slotIndex));
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - Open: Should reopen and read persisted data")]
    public void Open_ShouldReopenAndReadPersistedData()
    {
        var dataStream = new MemoryStream();
        var journal = new MemoryStream();
        PageId savedPageId;
        int savedSlot;
        byte[] original = CreateTuplePayload(42, "Persisted");

        // Create, write, and dispose
        using (var storage = DocumentStorage.Create(
            new StorageStream(dataStream),
            new StorageStream(journal),
            StorageStream.FromInMemory(),
            "persist-test"))
        {
            (savedPageId, savedSlot) = Insert(storage, original);
        }

        // Reopen from a copy of the data (MemoryStream.ToArray works after dispose)
        var dataBuffer = dataStream.ToArray();
        var log = new MemoryStream();
        log.Write(journal.ToArray());
        log.Position = 0;

        using (var storage = DocumentStorage.Open(
            new StorageStream(new MemoryStream(dataBuffer)),
            new StorageStream(log),
            StorageStream.FromInMemory()))
        {
            var result = storage.ReadEntry(savedPageId, savedSlot);
            result.ToArray().ShouldBe(original);
        }
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - Open: Should reopen from raw Stream overload")]
    public void Open_ShouldReopenFromRawStream()
    {
        var dataStream = new MemoryStream();
        var journal = new MemoryStream();
        byte[] original = CreateTuplePayload(7, "RawStream");
        PageId savedPageId;
        int savedSlot;

        using (var storage = DocumentStorage.Create(
            new StorageStream(dataStream),
            new StorageStream(journal),
            StorageStream.FromInMemory(),
            "raw-test"))
        {
            (savedPageId, savedSlot) = Insert(storage, original);
        }

        var dataBuffer = dataStream.ToArray();
        var log = new MemoryStream();
        log.Write(journal.ToArray());
        log.Position = 0;

        using (var storage = DocumentStorage.Open(
            new MemoryStream(dataBuffer),
            log,
            new MemoryStream()))
        {
            var result = storage.ReadEntry(savedPageId, savedSlot);
            result.ToArray().ShouldBe(original);
        }
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - GetUnitIterator: Should iterate all living documents")]
    public void GetUnitIterator_ShouldIterateAllLivingDocuments()
    {
        using var storage = CreateInMemory("iter-test");

        var doc1 = CreateTuplePayload(1, "One");
        var doc2 = CreateTuplePayload(2, "Two");
        var doc3 = CreateTuplePayload(3, "Three");

        Insert(storage, doc1);
        var (page2, slot2) = Insert(storage, doc2);
        Insert(storage, doc3);

        // Delete the second document
        using (var transaction = storage.BeginTransaction())
        {
            storage.DeleteEntry(transaction, page2, slot2);
            transaction.Commit();
        }

        var ids = new System.Collections.Generic.List<int>();
        using var iterator = storage.GetUnitIterator();
        while (iterator.MoveNext())
        {
            var tuple = StorageTuple.FromBytes(iterator.Current.Data.Span);
            tuple.TryGetField("id", out var idField).ShouldBeTrue();
            ids.Add(BitConverter.ToInt32(idField.Value.Span));
        }

        ids.Count.ShouldBe(2);
        ids[0].ShouldBe(1);
        ids[1].ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - InsertEntry: Large documents should span multiple pages")]
    public void InsertEntry_LargeDocuments_ShouldSpanMultiplePages()
    {
        using var storage = CreateInMemory("large-test");

        // Each page body is ~8096 bytes minus slot overhead.
        // Insert documents large enough to force a new page allocation.
        var bigDoc1 = new byte[4000];
        var bigDoc2 = new byte[4000];
        var bigDoc3 = new byte[4000];

        Random.Shared.NextBytes(bigDoc1);
        Random.Shared.NextBytes(bigDoc2);
        Random.Shared.NextBytes(bigDoc3);

        var (page1, _) = Insert(storage, bigDoc1);
        var (page2, _) = Insert(storage, bigDoc2);
        var (page3, _) = Insert(storage, bigDoc3);

        // At least one of the later docs should overflow to a new page
        ((long)page3).ShouldBeGreaterThan((long)page1, "Large documents should cause page overflow.");

        // Verify all documents read back correctly
        var result1 = storage.ReadEntry(page1, 0);
        result1.ToArray().ShouldBe(bigDoc1);
    }

    [Fact(DisplayName = "Cohesion Test [DocumentStorage] - Dispose: Should be idempotent")]
    public void Dispose_ShouldBeIdempotent()
    {
        var storage = DocumentStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "dispose-test");
        Insert(storage, CreateTuplePayload(1, "Dispose"));
        storage.Dispose();
        storage.Dispose(); // Should not throw
    }

    private static byte[] CreateTuplePayload(int id, string name)
    {
        return new StorageTuple(
            new StorageTupleField("id", BitConverter.GetBytes(id)),
            new StorageTupleField("name", name.ToUtf8()))
            .ToBytes();
    }
}
