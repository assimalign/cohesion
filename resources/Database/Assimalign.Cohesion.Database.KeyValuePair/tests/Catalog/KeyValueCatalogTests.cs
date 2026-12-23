using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Catalog.Tests;

/// <summary>
/// The key-value catalog: index registrations and the entry-space format version
/// share the database's storage and reload across a reopen.
/// </summary>
public class KeyValueCatalogTests
{
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Should report defaults on an empty catalog")]
    public void Open_EmptyCatalog_ShouldReportDefaults()
    {
        // Arrange
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "kv");

        // Act
        var catalog = KeyValueCatalog.Open(storage);

        // Assert
        catalog.EntrySpaceFormatVersion.ShouldBe(1);
        catalog.GetIndexRegistrations().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - SaveIndexRegistrations: Should persist and reload registrations across a reopen")]
    public async Task SaveIndexRegistrations_AcrossReopen_ShouldReload()
    {
        // Arrange: retain every file across the reopen.
        var data = new MemoryStream();
        var journal = new MemoryStream();
        var backup = new MemoryStream();
        var registrations = new List<BTreeIndexRegistration>
        {
            new(2, new IndexDefinition("key", IndexKind.BTree, IsUnique: true), RootPageId: 7),
        };

        using (var storage = KeyValueStorage.Create(new NonClosingStream(data), new NonClosingStream(journal), new NonClosingStream(backup), "kv"))
        {
            var catalog = KeyValueCatalog.Open(storage);

            // Act
            await catalog.SaveIndexRegistrationsAsync(registrations);
            await catalog.SetEntrySpaceFormatVersionAsync(1);
            CheckStamps(storage);
        }

        data.Position = 0;
        journal.Position = 0;
        backup.Position = 0;

        using (var reopened = KeyValueStorage.Open(new NonClosingStream(data), new NonClosingStream(journal), new NonClosingStream(backup)))
        {
            var catalog = KeyValueCatalog.Open(reopened);

            // Assert
            CheckStamps(reopened);
            catalog.EntrySpaceFormatVersion.ShouldBe(1);
            var loaded = catalog.GetIndexRegistrations().ShouldHaveSingleItem();
            loaded.ObjectId.ShouldBe(2UL);
            loaded.Definition.Name.ShouldBe("key");
            loaded.Definition.IsUnique.ShouldBeTrue();
            loaded.RootPageId.ShouldBe(7);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - SaveIndexRegistrations: Should replace the stored set on re-export")]
    public async Task SaveIndexRegistrations_OnReExport_ShouldReplaceStoredSet()
    {
        // Arrange
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "kv");
        var catalog = KeyValueCatalog.Open(storage);

        await catalog.SaveIndexRegistrationsAsync(new List<BTreeIndexRegistration>
        {
            new(2, new IndexDefinition("key", IndexKind.BTree, IsUnique: true), RootPageId: 3),
        });

        // Act: the engine re-exports a changed registration set.
        await catalog.SaveIndexRegistrationsAsync(new List<BTreeIndexRegistration>
        {
            new(2, new IndexDefinition("key", IndexKind.BTree, IsUnique: true), RootPageId: 11),
        });

        // Assert
        catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId.ShouldBe(11);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Repeated catalog writes preserve both stamps and stay isolated from entry mutations")]
    public async Task SaveIndexRegistrationsAsync_RepeatedWrites_ShouldProtectReservedOwnerAsync()
    {
        // Arrange
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "kv");
        var catalog = KeyValueCatalog.Open(storage);
        using (var insert = storage.BeginTransaction())
        {
            storage.InsertEntry(insert, 1, new byte[RecordVersionStamp.HeaderSize]);
            insert.Commit();
        }

        // Act
        for (int i = 1; i <= 3; i++)
        {
            await catalog.SetEntrySpaceFormatVersionAsync(i, CancellationToken.None);
            await catalog.SaveIndexRegistrationsAsync(
                [new((ulong)long.MaxValue, new IndexDefinition("key", IndexKind.BTree, IsUnique: true), i + 3)], CancellationToken.None);
            CheckStamps(storage);
        }

        // Assert
        using var bracket = storage.BeginTransaction();
        using var iterator = storage.GetUnitIterator(1UL << 63);
        iterator.MoveNext().ShouldBeTrue();
        var unit = iterator.Current;
        Should.Throw<ArgumentException>(() => storage.InsertEntry(bracket, 1UL << 63, [1])).ParamName.ShouldBe("ownerId");
        Should.Throw<ArgumentException>(() => storage.UpdateEntry(bracket, unit.PageId, unit.SlotIndex, [1])).ParamName.ShouldBe("pageId");
        Should.Throw<ArgumentException>(() => storage.DeleteEntry(bracket, unit.PageId, unit.SlotIndex)).ParamName.ShouldBe("pageId");
        bracket.Rollback();
        var reopened = KeyValueCatalog.Open(storage);
        reopened.EntrySpaceFormatVersion.ShouldBe(3);
        reopened.GetIndexRegistrations().ShouldHaveSingleItem().ObjectId.ShouldBe((ulong)long.MaxValue);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Registrations reject owners outside the positive tree sequence range on write and load")]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(long.MinValue)]
    [InlineData(-1L)]
    public async Task SaveIndexRegistrationsAsync_InvalidTreeOwner_ShouldRefuseBeforeWritingAsync(long owner)
    {
        // Arrange
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "kv");
        var catalog = KeyValueCatalog.Open(storage);
        long before = storage.WriteAheadJournal.LastLsn;
        var key = new IndexDefinition("key", IndexKind.BTree, IsUnique: true);

        // Act
        var refusal = await Should.ThrowAsync<ArgumentException>(async () =>
            await catalog.SaveIndexRegistrationsAsync([new(unchecked((ulong)owner), key, 7)]));

        // Assert
        refusal.ParamName.ShouldBe("registrations");
        storage.WriteAheadJournal.LastLsn.ShouldBe(before);
        catalog.GetIndexRegistrations().ShouldBeEmpty();
        byte[] record = new DatabaseKeyWriter().AppendInt32(1).AppendInt32(1).AppendInt64(owner)
            .AppendString("key", Collation.Binary).AppendInt8((sbyte)IndexKind.BTree).AppendBoolean(true).AppendInt64(7).ToArray();
        var location = KeyValueCatalog.CommitRecord(storage, null, record, CancellationToken.None);
        var error = Should.Throw<KeyValueCatalogException>(() => KeyValueCatalog.Open(storage));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06105");
        StorageCorruptionException.Find(error).ShouldNotBeNull().PageId.ShouldBe(location.PageId);
        error.Message.ShouldContain(ErrorMessages.PrimaryIndexRegistrationInvalid, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A freed entry slot can hold a protected catalog record on page reuse")]
    public async Task SetEntrySpaceFormatVersionAsync_ReusedEntryPage_ShouldRejectStaleEntryLocationsAsync()
    {
        // Arrange
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "kv");
        var catalog = KeyValueCatalog.Open(storage);
        (PageId PageId, int SlotIndex) entry;
        using (var insert = storage.BeginTransaction())
        {
            entry = storage.InsertEntry(insert, 1, new byte[16]);
            insert.Commit();
        }
        using (var delete = storage.BeginTransaction())
        {
            storage.DeleteEntry(delete, entry.PageId, entry.SlotIndex);
            delete.Commit();
        }

        // Act
        await catalog.SetEntrySpaceFormatVersionAsync(5, CancellationToken.None);

        // Assert
        storage.TryReadRecord(entry.PageId, entry.SlotIndex, 1, out _).ShouldBeFalse();
        storage.TryReadRecord(entry.PageId, entry.SlotIndex, 1UL << 63, out var record).ShouldBeTrue();
        record[..16].ToArray().ShouldBe(new byte[16]);
        using var stale = storage.BeginTransaction();
        Should.Throw<ArgumentException>(() => storage.DeleteEntry(stale, entry.PageId, entry.SlotIndex));
        stale.Rollback();
        KeyValueCatalog.Open(storage).EntrySpaceFormatVersion.ShouldBe(5);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A maximum-size registration relocates and keeps its zero stamps on disk")]
    public async Task SaveIndexRegistrationsAsync_FullPageRecord_ShouldRelocateAndReopenAsync()
    {
        // Arrange. The marker keeps the original page allocated and leaves too little room for the replacement.
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        using var storage = KeyValueStorage.Create(data, journal, backup, "kv");
        var catalog = KeyValueCatalog.Open(storage);
        var original = new BTreeIndexRegistration(2, new IndexDefinition("k"), 7);
        await catalog.SaveIndexRegistrationsAsync([original], CancellationToken.None);
        var first = RegistrationSlot(storage);
        await catalog.SetEntrySpaceFormatVersionAsync(5, CancellationToken.None);
        var replacement = WithExtraNameBytes(original, SlottedPage.MaxRecordSize - first.Length);

        // Act
        await catalog.SaveIndexRegistrationsAsync([replacement], CancellationToken.None);
        storage.Checkpoint();

        // Assert
        using var reopened = KeyValueStorage.Open(new MemoryStream(data.ToArray()), new MemoryStream(journal.ToArray()),
            new MemoryStream(backup.ToArray()), checkpointOnOpen: false);
        using (var page = reopened.PageManager.GetPage(first.PageId))
        {
            new SlottedPage(page.Page).GetSlotLength(first.SlotIndex).ShouldBe(0);
        }
        var moved = RegistrationSlot(reopened);
        moved.PageId.ShouldNotBe(first.PageId);
        moved.Length.ShouldBe(SlottedPage.MaxRecordSize);
        CheckStamps(reopened);
        KeyValueCatalog.Open(reopened).GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(replacement);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - One byte beyond the catalog record limit rolls back a registration replacement")]
    public async Task SaveIndexRegistrationsAsync_OversizeReplacement_ShouldRetainPublishedAndStoredListAsync()
    {
        // Arrange
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "kv");
        var catalog = KeyValueCatalog.Open(storage);
        var original = new BTreeIndexRegistration(2, new IndexDefinition("k"), 7);
        await catalog.SaveIndexRegistrationsAsync([original], CancellationToken.None);
        var first = RegistrationSlot(storage);
        var oversized = WithExtraNameBytes(original, SlottedPage.MaxRecordSize + 1 - first.Length);

        // Act
        var failure = await Should.ThrowAsync<SlottedPageException>(async () =>
            await catalog.SaveIndexRegistrationsAsync([oversized], CancellationToken.None));

        // Assert
        failure.Message.ShouldContain($"{SlottedPage.MaxRecordSize + 1} bytes", Case.Sensitive);
        storage.IsOffline.ShouldBeFalse();
        catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(original);
        KeyValueCatalog.Open(storage).GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(original);
        RegistrationSlot(storage).ShouldBe(first);
    }

    // Each additional ASCII letter occupies one byte in the binary collation.
    private static BTreeIndexRegistration WithExtraNameBytes(BTreeIndexRegistration registration, int extra)
        => registration with { Definition = new IndexDefinition(registration.Definition.Name + new string('x', extra)) };

    private static (PageId PageId, int SlotIndex, int Length) RegistrationSlot(KeyValueStorage storage)
    {
        using var iterator = storage.GetUnitIterator(KeyValueStorage.CatalogOwner);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            var reader = new DatabaseKeyReader(unit.Data.Span[RecordVersionStamp.HeaderSize..]);
            if (reader.ReadInt32() == 1) { return (unit.PageId, unit.SlotIndex, unit.Data.Length); }
        }
        throw new InvalidOperationException("Missing registration record.");
    }

    private static void CheckStamps(KeyValueStorage storage)
    {
        var kinds = new List<int>();
        using var iterator = storage.GetUnitIterator(1UL << 63);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            storage.PageManager.GetPageOwner(unit.PageId).ShouldBe(1UL << 63);
            unit.Data[..16].ToArray().ShouldBe(new byte[16]);
            var payload = new DatabaseKeyReader(unit.Data.Span[16..]);
            kinds.Add(payload.ReadInt32());
        }
        kinds.Sort();
        kinds.ShouldBe(new[] { 1, 2 });
    }

    /// <summary>
    /// Keeps the underlying buffer alive when the storage disposes its streams.
    /// </summary>
    private sealed class NonClosingStream : Stream
    {
        private readonly MemoryStream _inner;

        internal NonClosingStream(MemoryStream inner) => _inner = inner;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing) { /* leave the inner stream open */ }
    }
}
