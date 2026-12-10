using System;
using System.Buffers.Binary;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingDocumentLengthTests
{
    private const int calls = 1000;
    private readonly ITestOutputHelper _output;

    public PostingDocumentLengthTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: an invalid document marker varbyte identifies the damaged leaf")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetDocumentLength_InvalidMarkerVarbyte_ShouldReportOriginatingLeaf(bool external)
    {
        // Arrange: the hidden empty term has one inline marker or one external leaf.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        using (var seed = harness.Storage.BeginTransaction())
        {
            for (int id = 0; id < (external ? 128 : 1); id++)
            { await index.InsertAsync(seed, writer, (ulong)id, 17, []); }
            seed.Commit();
        }
        var snapshot = PostingTestModel.View(20);
        index.GetDocumentLength(snapshot, 0).ShouldBe(17);
        long leaf = DamageFirstMarker(harness, index, external);

        // Act
        var error = Should.Throw<IndexCorruptionException>(() => index.GetDocumentLength(snapshot, 0));
        var control = Should.Throw<IndexCorruptionException>(() => ReadWithCursorArrays(index, snapshot, 0));

        // Assert
        error.PageId.ShouldBe(leaf);
        error.IndexName.ShouldBe(PostingTestModel.Name);
        error.Message.ShouldStartWith(IndexCorruptionException.ErrorCode);
        control.PageId.ShouldBe(leaf);
        control.Message.ShouldBe(error.Message);
    }

    private static long DamageFirstMarker(IndexTestHarness harness, PostingIndex index, bool external)
    {
        long damaged = 0;
        using var bracket = harness.Storage.BeginTransaction();
        index.Latch.EnterWrite();
        try
        {
            foreach (var page in harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner))
            {
                using var pin = harness.Storage.PageManager.GetPage(page);
                var body = pin.Page.AsBodySpan();
                int record, available;
                if (external)
                {
                    if (!body.StartsWith("PGST"u8) || body[5] != 0) { continue; }
                    record = 32;
                    available = BinaryPrimitives.ReadUInt16LittleEndian(body[8..]) - record;
                }
                else
                {
                    if (!BTreeNode.IsCurrentFormat(body)) { continue; }
                    var node = new BTreeNode(body);
                    node.GetKey(0).IsEmpty.ShouldBeTrue();
                    var payload = node.GetPayload(0);
                    ((ReadOnlySpan<byte>)body).Overlaps(payload, out int state).ShouldBeTrue();
                    record = state + 16;
                    available = payload.Length - 16;
                }
                // The reference varbyte runs off the end of an inline value or overflows
                // its tenth byte on the external leaf. Both decoders must report this page.
                body[record].ShouldBe((byte)0);
                using var writable = harness.Storage.OpenPageForWrite(bracket, page, index.Latch);
                writable.Page.AsBodySpan().Slice(record, Math.Min(10, available)).Fill(0xff);
                writable.MarkDirty();
                damaged = page;
                break;
            }
        }
        finally { index.Latch.ExitWrite(); }
        damaged.ShouldBeGreaterThan(0);
        bracket.Commit();
        return damaged;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a thousand warm document-length lookups avoid result and payload arrays")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetDocumentLength_WarmedExternalMarkerLeaf_ShouldAvoidPerCallArrays(bool present)
    {
        // Arrange: 128 even references promote the document markers to one external leaf.
        // The absent reference lies between two live documents with different lengths.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        using (var build = harness.Storage.BeginTransaction())
        {
            for (ulong reference = 0; reference < 256; reference += 2)
            { await index.InsertAsync(build, writer, reference, (int)reference + 1, []); }
            build.Commit();
        }
        var snapshot = PostingTestModel.View(20);
        ulong lookup = present ? 128UL : 129UL;
        int? expected = present ? 129 : null;
        index.GetDocumentLength(snapshot, lookup).ShouldBe(expected);
        ReadWithCursorArrays(index, snapshot, lookup).ShouldBe(expected);

        // Act: warm both paths, then take the best of three thousand-call samples per path.
        long direct = long.MaxValue, withArrays = long.MaxValue;
        for (int round = 0; round < 4; round++)
        {
            long actual = Measure(index, snapshot, lookup, expected, control: false);
            long control = Measure(index, snapshot, lookup, expected, control: true);
            if (round == 0) { continue; }
            direct = Math.Min(direct, actual);
            withArrays = Math.Min(withArrays, control);
        }

        // Assert: the control exercises the same dictionary and posting leaf through the
        // previous batch implementation. Restoring either cursor array erases part of the gap.
        _output.WriteLine($"{(present ? "Present" : "Absent")} marker: {calls} calls, direct {direct} bytes ({direct / (double)calls:F1}/call), cursor-array control {withArrays} bytes ({withArrays / (double)calls:F1}/call).");
        direct.ShouldBeLessThanOrEqualTo(224L * calls);
        (withArrays - direct).ShouldBeGreaterThanOrEqualTo(600L * calls);
    }

    private static long Measure(PostingIndex index, TransactionSnapshot snapshot, ulong reference, int? expected, bool control)
    {
        int matches = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < calls; i++)
        {
            int? length = control ? ReadWithCursorArrays(index, snapshot, reference) : index.GetDocumentLength(snapshot, reference);
            if (length == expected) { matches++; }
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        matches.ShouldBe(calls);
        return bytes;
    }

    private static int? ReadWithCursorArrays(PostingIndex index, TransactionSnapshot snapshot, ulong reference)
    {
        var position = new PostingPosition(reference, 0);
        var slot = new PostingRecord[1];
        var payload = new byte[PostingIndex.MaxPayloadLength];
        bool done;
        do
        {
            if (index.ReadBatch(default, snapshot, ref position, slot, payload, out done, default) != 0)
            {
                return slot[0].Reference == reference ? BinaryPrimitives.ReadInt32LittleEndian(slot[0].Payload.Span) : null;
            }
        } while (!done && position.Reference == reference);
        return null;
    }
}
