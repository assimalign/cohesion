using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class StorageCorruptionTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Short headers are located truncation, not unsupported formats (w11 review)")]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(17)]
    public void Decode_TruncatedHeader_ShouldPreserveLocationWithoutFormatRefusal(int length)
    {
        // Arrange
        var bytes = new byte[length];
        if (length > 16) { bytes[16] = 1; } // Readable node kind, missing version byte.
        var page = (PageId)9L;

        // Act
        var failure = Should.Throw<StorageCorruptionException>(() => GraphRecordCodec.Decode(bytes, page, 3));

        // Assert
        failure.PageId.ShouldBe(page);
        failure.SlotIndex.ShouldBe(3);
        failure.Code.ShouldBe("CK06003");
        failure.Message.ShouldContain("truncat");
        failure.InnerException.ShouldBeOfType<EndOfStreamException>();
        failure.Message.ShouldNotContain("recreate");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Conformance: a corrupt page fails the operation with database, page and CK06003")]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task Read_CorruptPage_ShouldReportDatabaseAndPage(bool query, int wrapper)
    {
        // Arrange
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("corruption-engine", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("corrupt", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var node = await database.CreateNodeAsync(session, ["Person"], cancellationToken: CancellationToken.None);
        var storage = database.DataStorage;
        var pageId = storage.GetOwnerPages(2UL).First();
        var other = Enumerable.Range(1, (int)storage.PageManager.PageCount - 1)
            .Select(page => (PageId)(long)page)
            .First(page => page != pageId && storage.FreeSpaceMap.IsAllocated(page));
        int capacity = storage.BufferPoolCapacity;
        storage.BufferPoolCapacity = 1;
        using (storage.PageManager.GetPage(other)) { }
        storage.BufferPoolCapacity = capacity;
        var faults = strategy.Faults("corrupt");
        await using var transaction = await session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        faults.RottenPage = pageId;
        if (wrapper != 0)
        {
            faults.WrapCorruption = corruption =>
            {
                var coded = new DatabaseException("Storage read failed.", [new Diagnostic
                { Code = "CG06018", Message = "Storage read failed.", Severity = DiagnosticSeverity.Error }], corruption);
                return wrapper == 1 ? coded : new AggregateException(new InvalidOperationException("Cleanup failed."), coded);
            };
        }

        try
        {
            // Act
            var failure = await Should.ThrowAsync<DatabaseCorruptionException>(async () =>
            {
                if (query)
                {
                    var result = (await session.ExecuteAsync("MATCH (n:Person) RETURN COUNT(*) AS total", cancellationToken: CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
                    await using (result)
                    {
                        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { }
                    }
                }
                else
                {
                    await database.GetNodeAsync(session, node.Id, CancellationToken.None);
                }
            });

            // Assert
            failure.Code.ShouldBe("CK06003");
            failure.Database.ShouldBe((DatabaseName)"corrupt");
            failure.PageId.ShouldBe(pageId);
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(failure.Code);
            failure.InnerException.ShouldBeOfType<StorageCorruptionException>().PageId.ShouldBe(pageId);
            failure.Message.ShouldContain("corrupt", Case.Sensitive);
            failure.Message.ShouldContain("page " + (long)pageId, Case.Sensitive);
            faults.RottenPageReads.ShouldBeGreaterThan(0);
            var aborted = await Should.ThrowAsync<DatabaseException>(() => database.GetNodeAsync(session, node.Id, CancellationToken.None).AsTask());
            aborted.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04007");
            aborted.InnerException.ShouldBeSameAs(failure);
            aborted.Message.ShouldContain(failure.Message, Case.Sensitive);
            aborted.Message.ShouldNotContain("CK06003:", Case.Sensitive);
        }
        finally { faults.Clear(); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Open: wrapped corruption retains the area and model diagnostics")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_WrappedCorruption_ShouldRetainModelDiagnostic(bool aggregate)
    {
        // Arrange: a coded storage-open failure, optionally grouped with a cleanup failure.
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("corruption-engine", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("corrupt", CancellationToken.None);
        await database.DisposeAsync();
        var cause = new StorageCorruptionException((PageId)9L, "Page 9 failed checksum verification.");
        var coded = new DatabaseException("Storage open failed.", [new Diagnostic
        { Code = "CG06018", Message = "Storage open failed.", Severity = DiagnosticSeverity.Error }], cause);
        strategy.OpenFailure = aggregate ? new AggregateException(new InvalidOperationException("Cleanup failed."), coded) : coded;

        // Act
        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(() => engine.OpenDatabaseAsync("corrupt", CancellationToken.None).AsTask());

        // Assert: a failed open publishes nothing, and the files remain usable after the fault clears.
        failure.Code.ShouldBe("CK06003");
        failure.PageId.ShouldBe((PageId)9L);
        failure.InnerException.ShouldBeSameAs(cause);
        failure.Diagnostics.Select(diagnostic => diagnostic.Code).ShouldBe(["CK06003", "CG06018"]);
        strategy.OpenFailure = null;
        (await engine.OpenDatabaseAsync("corrupt", CancellationToken.None)).Name.ShouldBe((DatabaseName)"corrupt");
    }
}
