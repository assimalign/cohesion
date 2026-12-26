using System;
using System.IO;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Blob.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Blob.Catalog.Tests;

public sealed class CatalogDecodeLocationTests
{
    [Fact(DisplayName = "Cohesion Test [Blob.Catalog] - Exceptions: legacy constructors retain caller messages and causes (#1470)")]
    public void Exception_LegacyConstructors_ShouldRetainCallerContract()
    {
        var cause = new InvalidOperationException("caller cause");
        var plain = new BlobCatalogException("caller message");
        var wrapped = new BlobCatalogException("caller message", cause);
        plain.Message.ShouldBe("caller message");
        plain.InnerException.ShouldBeNull();
        plain.Diagnostics.ShouldBeEmpty();
        wrapped.Message.ShouldBe("caller message");
        wrapped.InnerException.ShouldBeSameAs(cause);
        wrapped.Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Catalog] - Decoding: confirmed malformed metadata reports page and slot (#1372)")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Read_MalformedMetadata_ShouldRetainCatalogErrorAndReportLocation(bool purge, bool format)
    {
        using var storage = BlobStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "decode");
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        var id = Guid.NewGuid();
        var container = new BlobContainerMetadata(id, "items", DatabaseObjectOwner.Adhoc, null);
        byte[] original = BlobCatalogCodec.Encode(new CatalogRecord(container, null), TransactionSequence.None);
        (PageId PageId, int SlotIndex) location;
        using (var bracket = storage.BeginTransaction())
        {
            location = storage.InsertEntry(bracket, original);
            bracket.Commit();
        }
        var catalog = purge ? BlobCatalog.Open(storage, coordinator) : null;
        if (catalog is not null)
        {
            var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
            await catalog.SaveContainerAsync(container, writer);
            await coordinator.CommitAsync(writer);
            original = storage.ReadEntry(location.PageId, location.SlotIndex).ToArray();
        }
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        byte[] malformed = original.AsSpan().ToArray();
        malformed[format ? 17 : 16] = byte.MaxValue;
        using (var bracket = storage.BeginTransaction())
        {
            storage.UpdateEntry(bracket, location.PageId, location.SlotIndex, malformed);
            bracket.Commit();
        }
        try
        {
            var failure = Should.Throw<BlobCatalogException>(() =>
            {
                if (purge) { coordinator.RunVersionPurgePass(default); }
                else { BlobCatalog.Open(storage, coordinator); }
            });
            failure.Diagnostics.Count.ShouldBe(1);
            var diagnostic = failure.Diagnostics[0];
            diagnostic.Code.ShouldBe("CB06006");
            diagnostic.Message.ShouldBe(failure.Message);
            diagnostic.Severity.ShouldBe(Assimalign.Cohesion.Database.Types.DiagnosticSeverity.Error);
            diagnostic.Start.ShouldBeNull();
            diagnostic.End.ShouldBeNull();
            failure.Message.ShouldContain($"page {(long)location.PageId}", Case.Sensitive);
            failure.Message.ShouldContain($"slot {location.SlotIndex}", Case.Sensitive);
            if (format)
            {
                failure.IsFormatRefusal.ShouldBeTrue();
                StorageCorruptionException.Find(failure).ShouldBeNull();
                failure.InnerException.ShouldBeOfType<BlobCatalogException>().IsFormatRefusal.ShouldBeTrue();
            }
            else
            {
                var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
                corruption.PageId.ShouldBe(location.PageId);
                corruption.SlotIndex.ShouldBe(location.SlotIndex);
                corruption.InnerException.ShouldNotBeNull();
            }
        }
        finally
        {
            using var repair = storage.BeginTransaction();
            storage.UpdateEntry(repair, location.PageId, location.SlotIndex, original);
            repair.Commit();
        }
        if (purge) { coordinator.RunVersionPurgePass(default).ShouldBe(1); }
        (catalog ?? BlobCatalog.Open(storage, coordinator)).FindContainer("items", reader.Snapshot)
            .ShouldNotBeNull().Id.ShouldBe(id);
        await coordinator.RollbackAsync(reader);
    }
}
