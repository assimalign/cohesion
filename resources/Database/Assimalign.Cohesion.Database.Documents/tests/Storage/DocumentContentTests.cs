using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Documents.Internal;

namespace Assimalign.Cohesion.Database.Documents.Storage.Tests;

public sealed class DocumentContentTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - A surrogate encoded directly as invalid UTF-8 is refused")]
    public void ValidateContent_Utf8EncodedSurrogate_ShouldRejectInvalidBytes()
    {
        // Arrange
        byte[] bytes = [(byte)'"', 0xED, 0xA0, 0x80, (byte)'"'];

        // Act
        var error = Record.Exception(() => DocumentStorage.ValidateContent(bytes));

        // Assert
        error.ShouldBeOfType<JsonException>();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Invalid Unicode fails before the first content chunk")]
    [InlineData("\"\\uD800\"")]
    [InlineData("{\"\\uDC00\":0}")]
    public async Task WriteContentAsync_InvalidUnicode_ShouldLeaveNoChunks(string json)
    {
        // Arrange
        var token = CancellationToken.None;
        using var storage = Create();
        await using var coordinator = Coordinate(storage);
        var context = await coordinator.BeginAsync(IsolationLevel.Snapshot, token);
        byte[] bytes = Encoding.UTF8.GetBytes("[\"" + new string('x', DocumentChunkCodec.PayloadSize) + "\"," + json + "]");

        // Act
        await Should.ThrowAsync<JsonException>(() => storage.WriteContentAsync(coordinator, context, bytes, token).AsTask());

        // Assert
        Count(storage).ShouldBe(0);
        context.State.ShouldBe(TransactionState.Active);
        await coordinator.RollbackAsync(context, token);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - A raw upload refuses split lone surrogate escapes before publication")]
    [InlineData("\"\\uD800\"")]
    [InlineData("\"\\uD800")]
    [InlineData("{\"\\uDC00\":0}")]
    [InlineData("\"\\uD800\\u0041\"")]
    public async Task OpenWrite_InvalidUnicodeAcrossFlushes_ShouldAbortUpload(string json)
    {
        // Arrange
        var token = CancellationToken.None;
        using var storage = Create();
        await using var coordinator = Coordinate(storage);
        var context = await coordinator.BeginAsync(IsolationLevel.Snapshot, token);
        bool published = false;

        // Act
        await Should.ThrowAsync<JsonException>(async () =>
        {
            await using var upload = storage.OpenWrite(coordinator, context,
                _ => { published = true; return ValueTask.CompletedTask; }, () => coordinator.RollbackAsync(context), token);
            foreach (byte value in Encoding.UTF8.GetBytes(json))
            {
                upload.WriteByte(value);
                await upload.FlushAsync(token);
            }
        });

        // Assert
        published.ShouldBeFalse();
        context.State.ShouldBe(TransactionState.RolledBack);
        Count(storage).ShouldBe(0);

        byte[] valid = """["\uD83d\uDe00","\\ud800"]"""u8.ToArray();
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot, token);
        DocumentContentReference reference = default;
        await using (var upload = storage.OpenWrite(coordinator, next,
            value => { reference = value; return coordinator.CommitAsync(next, token); }, () => coordinator.RollbackAsync(next), token))
        {
            for (int i = 0; i < valid.Length; i++)
            {
                await upload.WriteAsync(valid.AsMemory(i, 1), token);
                await upload.FlushAsync(token);
            }
        }
        storage.ReadContent(reference).ToArray().ShouldBe(valid);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents] - Content: A failed chunk leaves the caller's transaction active (#1244)")]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task WriteContentAsync_ChunkFailure_ShouldLeaveCallerContextActive(int failAt, bool cancel)
    {
        // Arrange: chunk three is a partial buffer persisted by DisposeAsync.
        using var storage = Create();
        await using var coordinator = Coordinate(storage);
        using var cancellation = new CancellationTokenSource();
        var context = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        byte[] bytes = Encoding.UTF8.GetBytes("\"" + new string('x', 2 * DocumentChunkCodec.PayloadSize) + "\"");
        int chunks = 0;
        var cause = new IOException("Injected content chunk failure.");
        storage.BeforeContentChunkWrite = () =>
        {
            if (++chunks != failAt) { return; }
            if (cancel) { cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); }
            throw cause;
        };

        // Act
        try
        {
            if (cancel)
            {
                await Should.ThrowAsync<OperationCanceledException>(() => storage.WriteContentAsync(coordinator, context, bytes, cancellation.Token).AsTask());
            }
            else
            {
                (await Should.ThrowAsync<IOException>(() => storage.WriteContentAsync(coordinator, context, bytes, CancellationToken.None).AsTask())).ShouldBeSameAs(cause);
            }

            // Assert: storage neither ends nor undoes the logical transaction it borrowed.
            chunks.ShouldBe(failAt);
            context.State.ShouldBe(TransactionState.Active);
            Count(storage).ShouldBe(failAt - 1);
        }
        finally
        {
            storage.BeforeContentChunkWrite = null;
            if (context.State == TransactionState.Active) { await coordinator.RollbackAsync(context, CancellationToken.None); }
        }
        Count(storage).ShouldBe(0);
    }

    [Theory]
    [InlineData("{\"nested\":{\"values\":[1,true,null,\"hello\"]},\"empty\":{}}")]
    [InlineData("[{},[],\"text\",-2.5,false]")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("12.3400")]
    [InlineData("\"snow \\u2603\"")]
    public async Task JsonValuesPreserveExactBytes(string json)
    {
        using var storage = Create();
        await using var coordinator = Coordinate(storage);
        var context = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var bytes = Encoding.UTF8.GetBytes(json);
        var content = await storage.WriteContentAsync(coordinator, context, bytes);
        await coordinator.CommitAsync(context);
        storage.ReadContent(content).ToArray().ShouldBe(bytes);
        storage.Model.ShouldBe(StorageModel.Document);
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("[1,]")]
    [InlineData("1e100")]
    [InlineData("1e-100")]
    [InlineData("1.00000000000000000000000000001")]
    [InlineData("{\"a\":NaN}")]
    [InlineData("")]
    public async Task InvalidDocumentWritesNoChunks(string json)
    {
        using var storage = Create();
        await using var coordinator = Coordinate(storage);
        var context = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await Should.ThrowAsync<JsonException>(() => storage.WriteContentAsync(coordinator, context, Encoding.UTF8.GetBytes(json)).AsTask());
        Count(storage).ShouldBe(0);
        context.State.ShouldBe(TransactionState.Active);
        await coordinator.RollbackAsync(context);
    }

    [Fact]
    public async Task LargeNestedDocumentUsesStampedChunkChainAndSurvivesCrash()
    {
        var data = new MemoryStream();
        var journal = new MemoryStream();
        using var storage = DocumentStorage.Create(data, journal, new MemoryStream(), "crash");
        await using var coordinator = Coordinate(storage);
        byte[] bytes = Encoding.UTF8.GetBytes("{\"items\":[\"" + new string('x', 1_200_000) + "\"]}");
        var committed = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var content = await storage.WriteContentAsync(coordinator, committed, bytes);
        await coordinator.CommitAsync(committed);
        int count = Count(storage);
        count.ShouldBeGreaterThan(128);
        var abandoned = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await storage.WriteContentAsync(coordinator, abandoned, Encoding.UTF8.GetBytes("{\"partial\":true}"));
        // Drain journal buffering into the in-memory recovery image; MemoryStream
        // has no durable-flush contract.
        storage.WriteAheadJournal.Flush(forceDurable: false);

        using var recovered = DocumentStorage.Open(Clone(data), Clone(journal), new MemoryStream(), false);
        await using var recovery = Coordinate(recovered);
        recovery.AnalyzeAndScrub();
        recovery.CompleteRecovery();
        Count(recovered).ShouldBe(count);
        recovered.ReadContent(content).ToArray().ShouldBe(bytes);
        using var iterator = recovered.GetUnitIterator();
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            var stamps = RecordVersionStamp.ReadStamps(unit.Data.Span);
            stamps.Writer.ShouldBe(committed.Sequence);
            stamps.Deleter.ShouldBe(TransactionSequence.None);
            unit.Data.Span[16].ShouldBe((byte)3);
            unit.Data.Span[17].ShouldBe((byte)1);
        }
        await coordinator.RollbackAsync(abandoned);
    }

    [Fact]
    public async Task ReplacementRollbackRestoresOldChunksAndPurgeHonorsSnapshots()
    {
        using var storage = Create();
        await using var coordinator = Coordinate(storage);
        var write = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var old = await storage.WriteContentAsync(coordinator, write, Encoding.UTF8.GetBytes("[1,2,3]"));
        await coordinator.CommitAsync(write);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var remove = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await storage.TombstoneContentAsync(coordinator, remove, old);
        await coordinator.RollbackAsync(remove);
        storage.ReadContent(old).ToArray().ShouldBe(Encoding.UTF8.GetBytes("[1,2,3]"));
        var deleting = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await storage.TombstoneContentAsync(coordinator, deleting, old);
        await coordinator.CommitAsync(deleting);
        coordinator.RunVersionPurgePass(default).ShouldBe(0);
        await coordinator.CommitAsync(reader);
        coordinator.RunVersionPurgePass(default).ShouldBe(1);
        Count(storage).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents] - The stored checksum matches the CRC-32C check value")]
    public async Task ContentChecksum_AsciiDigits_ShouldMatchCrc32CVector()
    {
        using var storage = Create();
        await using var coordinator = Coordinate(storage);

        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var reference = await storage.WriteContentAsync(coordinator, writer, "123456789"u8.ToArray());
        await coordinator.CommitAsync(writer);

        reference.Checksum.ShouldBe(0xE3069283U);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents] - Stream splits preserve the complete content CRC-32C")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(DocumentChunkCodec.PayloadSize - 1)]
    [InlineData(DocumentChunkCodec.PayloadSize)]
    [InlineData(DocumentChunkCodec.PayloadSize + 1)]
    [InlineData(2 * 1024 * 1024 + 17)]
    public async Task ContentChecksum_SplitWrites_ShouldMatchWholeContentAndVerify(int length)
    {
        var random = new Random(42);
        var bytes = new byte[length];
        random.NextBytes(bytes);
        uint expected = Crc32C.Compute(bytes);
        var actual = new byte[length];

        // Exercise single-byte writes and one whole write before 200 seeded partitions.
        for (int pattern = 0; pattern < 202; pattern++)
        {
            using var storage = Create();
            await using var coordinator = Coordinate(storage);
            var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
            DocumentContentReference reference = default;
            await using (var upload = storage.OpenWrite(coordinator, writer, value =>
            {
                reference = value;
                return coordinator.CommitAsync(writer);
            }, () => coordinator.RollbackAsync(writer)))
            {
                int offset = 0;
                do
                {
                    int count = pattern switch
                    {
                        0 => 1,
                        1 => length,
                        _ => random.Next(1, Math.Min(length, 2 * DocumentChunkCodec.PayloadSize) + 1)
                    };
                    count = Math.Min(count, length - offset);
                    if (pattern % 2 == 0) { upload.Write(bytes.AsSpan(offset, count)); }
                    else { await upload.WriteAsync(bytes.AsMemory(offset, count), CancellationToken.None); }
                    offset += count;
                } while (offset < length);
            }

            writer.State.ShouldBe(TransactionState.Committed);
            reference.Length.ShouldBe(length);
            reference.Checksum.ShouldBe(expected);
            using var read = storage.OpenRead(reference);
            read.ReadExactly(actual);
            read.ReadByte().ShouldBe(-1);
            actual.AsSpan().SequenceEqual(bytes).ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents] - A changed payload bit on a valid page fails content verification")]
    public async Task Read_ChangedChunkPayload_ShouldReportChecksumCorruption()
    {
        using var storage = Create();
        await using var coordinator = Coordinate(storage);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        byte[] bytes = Encoding.UTF8.GetBytes("\"" + new string('x', 2 * DocumentChunkCodec.PayloadSize) + "\"");
        var reference = await storage.WriteContentAsync(coordinator, writer, bytes);
        await coordinator.CommitAsync(writer);

        // Write through storage so the page checksum covers the changed payload.
        var (page, slot) = DocumentStorage.UnpackLocation(reference.Head);
        byte[] chunk = storage.ReadEntry(page, slot).ToArray();
        chunk[^1] ^= 1;
        using (var transaction = storage.BeginTransaction())
        {
            storage.UpdateEntry(transaction, page, slot, chunk);
            transaction.Commit();
        }

        var failure = Should.Throw<StorageCorruptionException>(() => storage.ReadContent(reference));
        failure.Code.ShouldBe("CK06003");
        failure.Message.ShouldContain("content checksum", Case.Sensitive);
    }

    [Fact]
    public async Task ChecksumMismatchRejectsContent()
    {
        using var storage = Create();
        await using var coordinator = Coordinate(storage);
        var write = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var content = await storage.WriteContentAsync(coordinator, write, Encoding.UTF8.GetBytes("{\"x\":1}"));
        await coordinator.CommitAsync(write);
        Should.Throw<StorageCorruptionException>(() => storage.ReadContent(content with { Checksum = content.Checksum ^ 1 }));
    }

    private static DocumentStorage Create() => DocumentStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "test");
    private static TransactionCoordinator Coordinate(DocumentStorage storage) => new(storage, storage.WriteAheadJournal, storage.Records);
    private static int Count(DocumentStorage storage)
    {
        using var iterator = storage.GetUnitIterator();
        int count = 0;
        while (iterator.MoveNext()) { count++; }
        return count;
    }
    private static MemoryStream Clone(MemoryStream source)
    {
        var clone = new MemoryStream();
        source.WriteTo(clone);
        clone.Position = 0;
        return clone;
    }
}
