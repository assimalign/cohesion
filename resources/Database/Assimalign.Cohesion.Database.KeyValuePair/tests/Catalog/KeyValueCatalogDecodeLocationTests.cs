using System;
using System.IO;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Types;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.KeyValuePair.Catalog.Tests;

public sealed class KeyValueCatalogDecodeLocationTests
{
    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Catalog] - Load: confirmed malformed metadata reports page and slot (#1372)")]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_MalformedRecord_ShouldRetainCatalogErrorAndReportLocation(bool truncated)
    {
        if (!truncated)
        {
            var registration = new DatabaseKeyWriter().AppendInt32(1).AppendInt32(1)
                .AppendInt64(1).AppendString("key", Collation.Binary).AppendInt8((sbyte)Indexing.IndexKind.BTree)
                .AppendBoolean(true).AppendInt64(7).ToArray();
            registration[registration.AsSpan().IndexOf("key"u8)] = 0x80;
            CheckMalformedRecord(registration, invalidUtf8: true);
        }
        CheckMalformedRecord(truncated ? [255] : new DatabaseKeyWriter().AppendInt32(255).ToArray());
    }

    private static void CheckMalformedRecord(byte[] bytes, bool invalidUtf8 = false)
    {
        using var storage = KeyValueStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "decode");
        using var bracket = storage.BeginTransaction();
        var location = storage.InsertEntry(bracket, bytes);
        bracket.Commit();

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
        storage.DeleteEntry(repair, location.PageId, location.SlotIndex);
        repair.Commit();
        Should.NotThrow(() => KeyValueCatalog.Open(storage));
    }
}
