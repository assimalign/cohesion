using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed class CatalogDecodeLocationTests
{
    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - Exceptions: catalog failures retain codes, messages and causes (#1470)")]
    public void Exception_CatalogFailure_ShouldRetainCodeMessageAndCause()
    {
        // Arrange
        var cause = new InvalidOperationException("caller cause");

        // Act
        var plain = new DocumentCatalogException("CD06105", "caller message");
        var wrapped = new DocumentCatalogException("CD06105", "caller message", cause);

        // Assert
        plain.Message.ShouldBe("caller message");
        plain.InnerException.ShouldBeNull();
        plain.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD06105");
        wrapped.Message.ShouldBe("caller message");
        wrapped.InnerException.ShouldBeSameAs(cause);
        wrapped.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD06105");
    }

    /// <summary>
    /// Both registration scans reject a repeated physical owner before attaching the index.
    /// </summary>
    /// <param name="fence">Choose the format check or the catalog load.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Documents.Catalog] - Registration decoding: a duplicate owner identifies the second registration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_DuplicateRegistration_ShouldRefuseWithCatalogCodeAsync(bool fence)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = DocumentDatabaseEngine.Create("duplicate-registration", new());
        var database = await engine.CreateDatabaseAsync("indexed", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.CreateCollectionAsync("items", token);
        await session.ExecuteAsync("CREATE INDEX rank_index ON items (rank)", cancellationToken: token);
        byte[] registration;
        using (var scan = database.DataStorage.GetUnitIterator(1))
        {
            scan.MoveNext().ShouldBeTrue();
            registration = scan.Current.Data.ToArray();
        }
        (PageId PageId, int SlotIndex) duplicate;
        using (var bracket = database.DataStorage.BeginTransaction())
        {
            duplicate = database.DataStorage.InsertIndexRegistration(bracket, registration);
            bracket.Commit();
        }

        // Act
        var failure = Should.Throw<DocumentCatalogException>(() =>
        {
            if (fence) { DocumentCatalog.EnsureIndexFormat(database.DataStorage); }
            else { DocumentCatalog.Open(database.DataStorage, database.Coordinator); }
        });

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD06105");
        failure.PageId.ShouldBe(duplicate.PageId);
        failure.SlotIndex.ShouldBe(duplicate.SlotIndex);
        StorageCorruptionException.Find(failure).ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Catalog] - Registration decoding: malformed index metadata reports page and slot (#1372)")]
    [InlineData("truncated", false)]
    [InlineData("header", false)]
    [InlineData("format", false)]
    [InlineData("identity", false)]
    [InlineData("name", false)]
    [InlineData("utf8", false)]
    [InlineData("utf8", true)]
    [InlineData("truncated", true)]
    [InlineData("header", true)]
    [InlineData("format", true)]
    [InlineData("identity", true)]
    [InlineData("name", true)]
    public async Task Read_MalformedRegistration_ShouldReportPhysicalLocation(string damage, bool fence)
    {
        await using var engine = DocumentDatabaseEngine.Create("decode-registration", new());
        var database = await engine.CreateDatabaseAsync("indexed");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("CREATE INDEX rank_index ON items (rank)");
        StorageUnit unit;
        using (var scan = database.DataStorage.GetUnitIterator(1))
        {
            scan.MoveNext().ShouldBeTrue();
            unit = scan.Current;
        }
        byte[] original = unit.Data.ToArray();
        byte[] malformed = damage == "truncated" ? original[..^1] : original.AsSpan().ToArray();
        if (damage == "header") { malformed[16] = byte.MaxValue; }
        if (damage == "format") { malformed[17] = byte.MaxValue; }
        if (damage == "identity") { BinaryPrimitives.WriteInt64LittleEndian(malformed.AsSpan(26, 8), 0); }
        if (damage == "name") { BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(34, 4), -2); }
        if (damage == "utf8") { malformed[38] = 0x80; } // First name byte after the intact length.
        using (var bracket = database.DataStorage.BeginTransaction())
        {
            database.DataStorage.UpdateEntry(bracket, unit.PageId, unit.SlotIndex, malformed);
            bracket.Commit();
        }
        try
        {
            var failure = Should.Throw<DocumentCatalogException>(() =>
            {
                if (fence) { DocumentCatalog.EnsureIndexFormat(database.DataStorage); }
                else { DocumentCatalog.Open(database.DataStorage, database.Coordinator); }
            });
            failure.Diagnostics.Count.ShouldBe(1);
            var diagnostic = failure.Diagnostics[0];
            diagnostic.Code.ShouldBe("CD06105");
            diagnostic.Message.ShouldBe(failure.Message);
            diagnostic.Severity.ShouldBe(Assimalign.Cohesion.Database.Types.DiagnosticSeverity.Error);
            diagnostic.Start.ShouldBeNull();
            diagnostic.End.ShouldBeNull();
            failure.Message.ShouldContain($"page {(long)unit.PageId}", Case.Sensitive);
            failure.Message.ShouldContain($"slot {unit.SlotIndex}", Case.Sensitive);
            failure.PageId.ShouldBe(unit.PageId);
            failure.SlotIndex.ShouldBe(unit.SlotIndex);
            if (damage == "format")
            {
                failure.IsFormatRefusal.ShouldBeTrue();
                StorageCorruptionException.Find(failure).ShouldBeNull();
                failure.InnerException.ShouldBeOfType<DocumentCatalogException>().IsFormatRefusal.ShouldBeTrue();
            }
            else
            {
                var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
                corruption.Code.ShouldBe("CK06003");
                if (damage == "utf8")
                {
                    corruption.InnerException.ShouldBeOfType<DocumentCatalogException>()
                        .InnerException.ShouldBeOfType<System.Text.DecoderFallbackException>();
                }
                corruption.PageId.ShouldBe(unit.PageId);
                corruption.SlotIndex.ShouldBe(unit.SlotIndex);
            }
        }
        finally
        {
            using var repair = database.DataStorage.BeginTransaction();
            database.DataStorage.UpdateEntry(repair, unit.PageId, unit.SlotIndex, original);
            repair.Commit();
        }
        Should.NotThrow(() => DocumentCatalog.Open(database.DataStorage, database.Coordinator));
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - Index decoding: a malformed matching document reports its metadata location (#1372)")]
    public async Task SearchIndex_MalformedDocumentMetadata_ShouldReportLocation()
    {
        await using var engine = DocumentDatabaseEngine.Create("decode", new());
        var database = await engine.CreateDatabaseAsync("indexed");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        var collection = await session.GetCollectionAsync("items");
        await collection.PutAsync(session, "one", "{\"rank\":7}"u8.ToArray());
        await session.ExecuteAsync("CREATE INDEX rank_index ON items (rank)");
        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var metadata = database.Catalog.FindCollection("items", reader.Snapshot).ShouldNotBeNull();
        StorageUnit unit = default;
        using (var scan = database.DataStorage.GetUnitIterator(0))
        {
            while (scan.MoveNext())
            {
                if (scan.Current.Data.Span[16] == 2) { unit = scan.Current; break; }
            }
        }
        unit.Data.IsEmpty.ShouldBeFalse();
        byte[] original = unit.Data.ToArray();
        byte[] malformed = original.AsSpan().ToArray();
        malformed[16] = byte.MaxValue;
        using (var bracket = database.DataStorage.BeginTransaction())
        {
            database.DataStorage.UpdateEntry(bracket, unit.PageId, unit.SlotIndex, malformed);
            bracket.Commit();
        }
        try
        {
            var failure = await Should.ThrowAsync<DocumentCatalogException>(async () =>
                await database.Catalog.SearchIndexAsync(metadata.Id, "rank_index", 7, true, 7, true, reader.Snapshot));
            var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
            corruption.PageId.ShouldBe(unit.PageId);
            corruption.SlotIndex.ShouldBe(unit.SlotIndex);
        }
        finally
        {
            using var repair = database.DataStorage.BeginTransaction();
            database.DataStorage.UpdateEntry(repair, unit.PageId, unit.SlotIndex, original);
            repair.Commit();
        }
        (await database.Catalog.SearchIndexAsync(metadata.Id, "rank_index", 7, true, 7, true, reader.Snapshot))
            .ShouldHaveSingleItem().Id.ShouldBe("one");
        await database.Coordinator.RollbackAsync(reader);
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Catalog] - Decoding: confirmed malformed metadata reports page and slot (#1372)")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Read_MalformedMetadata_ShouldRetainCatalogErrorAndReportLocation(bool purge, bool fence)
    {
        await CheckMalformedMetadataAsync(purge, fence, invalidUtf8: false);
        // The format fence only reads collection headers. Open and the purge read names.
        if (!fence) { await CheckMalformedMetadataAsync(purge, fence, invalidUtf8: true); }
    }

    private static async Task CheckMalformedMetadataAsync(bool purge, bool fence, bool invalidUtf8)
    {
        using var storage = DocumentStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "decode");
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        var id = Guid.NewGuid();
        var collection = new DocumentCollectionMetadata(id, "items", DatabaseObjectOwner.Adhoc, null);
        byte[] original = DocumentCatalogCodec.Encode(new CatalogRecord(collection, null), TransactionSequence.None);
        (PageId PageId, int SlotIndex) location;
        using (var bracket = storage.BeginTransaction())
        {
            location = storage.InsertEntry(bracket, original);
            bracket.Commit();
        }
        var catalog = purge ? DocumentCatalog.Open(storage, coordinator) : null;
        if (catalog is not null)
        {
            var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
            await catalog.SaveCollectionAsync(collection, writer);
            await coordinator.CommitAsync(writer);
            original = storage.ReadEntry(location.PageId, location.SlotIndex).ToArray();
        }
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        byte[] malformed = original.AsSpan().ToArray();
        if (invalidUtf8) { malformed[38] = 0x80; } // First byte of the collection name.
        else { malformed[16] = byte.MaxValue; }
        using (var bracket = storage.BeginTransaction())
        {
            storage.UpdateEntry(bracket, location.PageId, location.SlotIndex, malformed);
            bracket.Commit();
        }
        try
        {
            var failure = Should.Throw<DocumentCatalogException>(() =>
            {
                if (fence) { DocumentCatalog.EnsureIndexFormat(storage); }
                else if (purge) { coordinator.RunVersionPurgePass(default); }
                else { DocumentCatalog.Open(storage, coordinator); }
            });
            failure.Message.ShouldContain($"page {(long)location.PageId}", Case.Sensitive);
            failure.Message.ShouldContain($"slot {location.SlotIndex}", Case.Sensitive);
            var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
            corruption.PageId.ShouldBe(location.PageId);
            corruption.SlotIndex.ShouldBe(location.SlotIndex);
            corruption.InnerException.ShouldNotBeNull();
            if (invalidUtf8)
            {
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD06105");
                corruption.Code.ShouldBe("CK06003");
                corruption.InnerException.ShouldBeOfType<DocumentCatalogException>()
                    .InnerException.ShouldBeOfType<System.Text.DecoderFallbackException>();
            }
        }
        finally
        {
            using var repair = storage.BeginTransaction();
            storage.UpdateEntry(repair, location.PageId, location.SlotIndex, original);
            repair.Commit();
        }
        if (purge) { coordinator.RunVersionPurgePass(default).ShouldBe(1); }
        (catalog ?? DocumentCatalog.Open(storage, coordinator)).FindCollection("items", reader.Snapshot)
            .ShouldNotBeNull().Id.ShouldBe(id);
        await coordinator.RollbackAsync(reader);
    }
}
