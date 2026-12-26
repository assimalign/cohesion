using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingBulkBuildTests
{
    private sealed record Document(ulong Reference, int Length, PostingTerm[] Terms);

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: an unenumerated build leaves its inputs, pages and handle untouched")]
    public async Task BulkBuild_WithoutEnumeration_ShouldLeaveHandleAvailableForLaterBuild()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var key = PostingTerm.EncodeKey("lazy");
        int pagesBefore = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        int inputReads = 0;
        var documents = Enumerable.Range(0, 1).Select(i =>
        {
            inputReads++;
            return ((ulong)i, 1);
        });
        var postings = Enumerable.Range(0, 1).Select(i =>
        {
            inputReads++;
            return (key, (ulong)i, ReadOnlyMemory<byte>.Empty);
        });

        // Act
        var unused = index.BulkBuild(writer, documents, postings);
        unused.GetEnumerator().Dispose();
        int pagesBeforeLaterBuild = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        var countersBeforeLaterBuild = index.GetCounters(key);
        var batches = index.BulkBuild(writer, [(7UL, 3)], [(key, 7UL, default)]).ToArray();

        // Assert
        inputReads.ShouldBe(0);
        pagesBeforeLaterBuild.ShouldBe(pagesBefore);
        countersBeforeLaterBuild.ShouldBe(default(PostingCounters));
        batches.ShouldBe(new[] { 2 });
        index.GetDocumentLength(writer, 7).ShouldBe(3);
        (await PostingTestModel.ReferencesAsync(index, writer, key)).ShouldBe(new ulong[] { 7 });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: a stopped build accepts ordinary inserts and retirement frees every owned page")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BulkBuild_InterruptedAfterCommittedBatches_ShouldAllowOrdinaryInsertAndReclaimOwner(bool invalidInput)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var key = PostingTerm.EncodeKey("wide");
        int initialPages = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        var documents = Enumerable.Range(0, 64).Select(i => ((ulong)i, 1));
        ReadOnlyMemory<byte> payload = new byte[PostingIndex.MaxPayloadLength];
        var postings = Enumerable.Range(0, 64).Select(i => (key, (ulong)i, payload));
        if (invalidInput) { postings = postings.Append((key, 63UL, payload)); }

        // Act
        using (var build = index.BulkBuild(writer, documents, postings).GetEnumerator())
        {
            build.MoveNext().ShouldBeTrue(); // Document markers.
            build.MoveNext().ShouldBeTrue(); // Wide postings have flushed detached slabs.
            if (invalidInput) { Should.Throw<IndexException>(() => build.MoveNext()).Message.ShouldContain("CK06108"); }
        }
        int stagedPages = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        index.GetCounters(key).ShouldBe(default(PostingCounters));
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(bracket, PostingTestModel.View(20), 7, 9, [new(key, new byte[] { 42 })]);
            bracket.Commit();
        }

        // Assert
        stagedPages.ShouldBeGreaterThan(initialPages);
        var reader = PostingTestModel.View();
        index.GetCounters(key).ShouldBe(new PostingCounters(1, 1, 9));
        index.GetDocumentLength(reader, 7).ShouldBe(9);
        await using (var cursor = index.OpenCursor(reader, key))
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(7UL);
            cursor.CurrentPayload.ToArray().ShouldBe(new byte[] { 42 });
            (await cursor.MoveNextAsync()).ShouldBeFalse();
        }

        // Act
        int pagesBeforeRetirement = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        var drop = await harness.BeginAsync();
        await manager.DropIndexAsync(drop, PostingTestModel.Owner, PostingTestModel.Name);
        await harness.CommitAsync(drop);
        int reclaimed = 0;
        while (harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner) > 0)
        {
            IndexRetirement.TryFreePages(harness.Storage, PostingTestModel.Owner, 2, CancellationToken.None, out int freed).ShouldBeTrue();
            freed.ShouldBeInRange(1, 2);
            reclaimed += freed;
        }

        // Assert
        manager.TryGetIndex(PostingTestModel.Owner, PostingTestModel.Name, out _).ShouldBeFalse();
        reclaimed.ShouldBe(pagesBeforeRetirement);
        reclaimed.ShouldBeGreaterThanOrEqualTo(stagedPages);
        harness.Storage.GetIndexOwners(0).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: a malformed posting beyond a committed batch leaves every reader empty")]
    [InlineData("descending term")]
    [InlineData("descending reference")]
    [InlineData("duplicate")]
    [InlineData("empty term")]
    [InlineData("large term")]
    [InlineData("large payload")]
    [InlineData("missing document")]
    public async Task BulkBuild_InvalidPostingAfterValidBatches_ShouldLeaveIndexEmpty(string fault)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var key = PostingTerm.EncodeKey("hot");
        var later = PostingTerm.EncodeKey("late");
        var documents = Enumerable.Range(0, 257).Where(i => i != 155).Select(i => ((ulong)i, 1));
        var postings = Enumerable.Range(0, 128).Select(i => (key, (ulong)(2 * i), ReadOnlyMemory<byte>.Empty));
        (IndexKey, ulong, ReadOnlyMemory<byte>) invalid = fault switch
        {
            "descending term" => (PostingTerm.EncodeKey("first"), 0, default),
            "descending reference" => (key, 253, default),
            "duplicate" => (key, 254, default),
            "empty term" => (default, 0, default),
            "large term" => (new IndexKey(Enumerable.Repeat(byte.MaxValue, PostingIndex.MaxTermLength + 1).ToArray()), 0, default),
            "large payload" => (later, 0, new byte[PostingIndex.MaxPayloadLength + 1]),
            "missing document" => (later, 155, default),
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };

        // Act
        var error = Should.Throw<IndexException>(() =>
            index.BulkBuild(writer, documents, postings.Append(invalid)).ToArray());

        // Assert
        error.Message.ShouldContain("CK06108");
        index.GetCounters(key).ShouldBe(default(PostingCounters));
        index.EnumerateTerms(IndexKeyRange.All).ShouldBeEmpty();
        index.GetDocumentLength(writer, 0).ShouldBeNull();
        index.GetDocumentLength(writer, 255).ShouldBeNull();
        (await PostingTestModel.ReferencesAsync(index, writer, key)).ShouldBeEmpty();
        var query = TextQuery.ParseLiteral("hot");
        await using var scan = index.OpenScan(writer, query);
        (await scan.MoveNextAsync()).ShouldBeFalse();
        index.FindTopK(writer, query, 1).Matches.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: invalid document markers leave the index empty")]
    [InlineData(127, 1)]
    [InlineData(126, 1)]
    [InlineData(128, -1)]
    public async Task BulkBuild_InvalidDocumentAfterValidBatches_ShouldRefuseInput(int reference, int length)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var markers = Enumerable.Range(0, 128).Select(i => ((ulong)i, 1)).Append(((ulong)reference, length));

        // Act
        var error = Should.Throw<IndexException>(() => index.BulkBuild(writer, markers, []).ToArray());

        // Assert
        error.Message.ShouldContain("CK06108");
        index.GetCounters(PostingTerm.EncodeKey("absent")).ShouldBe(default(PostingCounters));
        index.GetDocumentLength(writer, 0).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: a document without terms makes the index nonempty")]
    public async Task BulkBuild_NonemptyIndex_ShouldPreserveDocumentAndRefuseBuild()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(bracket, writer, 17, 31, []);
            bracket.Commit();
        }
        var term = PostingTerm.EncodeKey("new");

        // Act
        var error = Should.Throw<IndexException>(() =>
            index.BulkBuild(writer, [(20UL, 1)], [(term, 20UL, default)]).ToArray());

        // Assert
        error.Message.ShouldContain("CK06109");
        index.GetCounters(term).ShouldBe(new PostingCounters(0, 1, 31));
        index.GetDocumentLength(writer, 17).ShouldBe(31);
        index.GetDocumentLength(writer, 20).ShouldBeNull();
        index.EnumerateTerms(IndexKeyRange.All).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: a write between staging and installation survives the final emptiness check")]
    public async Task BulkBuild_WriteAfterLastBatch_ShouldRefuseInstallationAndPreserveWrite()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var staged = PostingTerm.EncodeKey("staged");
        using var build = index.BulkBuild(PostingTestModel.View(10), [(1UL, 9)], [(staged, 1UL, default)]).GetEnumerator();
        build.MoveNext().ShouldBeTrue();
        build.Current.ShouldBe(2);
        var live = PostingTerm.EncodeKey("live");
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(bracket, PostingTestModel.View(20), 2, 13, [new(live, default)]);
            bracket.Commit();
        }

        // Act
        var error = Should.Throw<IndexException>(() => build.MoveNext());

        // Assert
        error.Message.ShouldContain("CK06109");
        var reader = PostingTestModel.View();
        index.GetDocumentLength(reader, 1).ShouldBeNull();
        index.GetDocumentLength(reader, 2).ShouldBe(13);
        index.GetCounters(staged).ShouldBe(new PostingCounters(0, 1, 13));
        index.GetCounters(live).ShouldBe(new PostingCounters(1, 1, 13));
        index.EnumerateTerms(IndexKeyRange.All).ShouldBe(new[] { live });
        (await PostingTestModel.ReferencesAsync(index, reader, live)).ShouldBe(new ulong[] { 2 });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: an empty load succeeds once and a reattached empty index refuses a load")]
    public async Task BulkBuild_EmptyIndex_ShouldRequireFreshUnusedHandle()
    {
        // Arrange
        var data = new CrashSimulationStream(true);
        var journal = new CrashSimulationStream { DurableFlushesOnly = true };
        await using var harness = new IndexTestHarness(data, journal);
        var (manager, fresh) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var key = PostingTerm.EncodeKey("absent");

        // Reattach the empty index before its fresh handle has ever performed a load.
        await using var recovery = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), []);
        var reopened = PostingTestModel.Attach(recovery, manager.ExportRegistrations());

        // Act
        var reattachError = Should.Throw<IndexException>(() => reopened.BulkBuild(writer, [], []).ToArray());
        var build = fresh.BulkBuild(writer, [], []);
        int[] batches = build.ToArray();
        var repeatError = Should.Throw<IndexException>(() => build.ToArray());

        // Assert
        reattachError.Message.ShouldContain("CK06109");
        reopened.GetCounters(key).ShouldBe(default(PostingCounters));
        batches.ShouldBeEmpty();
        fresh.GetCounters(key).ShouldBe(default(PostingCounters));
        repeatError.Message.ShouldContain("CK06109");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: an input iterator can reuse the same key and payload buffers on each move")]
    public async Task BulkBuild_ReusedInputBuffersAcrossBatches_ShouldCopyBeforeAdvancing()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var documents = Enumerable.Range(0, 65).Select(i => ((ulong)i, 1));

        // Act
        int consumed = index.BulkBuild(writer, documents, ReusingBuffers()).Sum();

        // Assert
        consumed.ShouldBe(195);
        for (byte term = 1; term <= 2; term++)
        {
            await using var cursor = index.OpenCursor(writer, new IndexKey(new byte[] { term }));
            for (byte i = 0; i < 65; i++)
            {
                (await cursor.MoveNextAsync()).ShouldBeTrue();
                cursor.CurrentEntryReference.ShouldBe((ulong)i);
                cursor.CurrentPayload.ToArray().ShouldBe(new byte[] { term, i });
            }
            (await cursor.MoveNextAsync()).ShouldBeFalse();
        }

        static IEnumerable<(IndexKey, ulong, ReadOnlyMemory<byte>)> ReusingBuffers()
        {
            byte[] key = [0];
            byte[] payload = [0, 0];
            for (byte term = 1; term <= 2; term++)
            {
                key[0] = payload[0] = term;
                for (byte i = 0; i < 65; i++)
                {
                    payload[1] = i;
                    yield return (new IndexKey(key), i, payload);
                }
            }
            key[0] = payload[0] = payload[1] = 255;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: Should look documents up in the written pages only beyond the granted memory")]
    [InlineData(null, 3_000)]
    [InlineData(0, 3_000)]
    [InlineData(1, 1_976)]
    [InlineData(2, 952)]
    [InlineData(3, 0)]
    public async Task BulkBuild_ReservedMemory_ShouldReplaceLookups(int? grants, int lookups)
    {
        // Arrange: four documents share a group of the reference set, so 256 groups hold 1,024 documents.
        const int count = 3_000;
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var key = PostingTerm.EncodeKey("each");
        ulong[] references = Enumerable.Range(0, count).Select(i => ((ulong)i / 4 << 16) + (ulong)i % 4).ToArray();
        int branches = 0, asked = 0;
        index.BranchSearchedForTest = _ => branches++;
        Func<long, bool>? reserve = grants is null ? null : bytes =>
        {
            bytes.ShouldBe(PostingReferenceSet.SegmentBytes);
            return asked++ < grants;
        };

        // Act
        int consumed = index.BulkBuild(writer, references.Select(reference => (reference, 1)),
            references.Select(reference => (key, reference, ReadOnlyMemory<byte>.Empty)), reserve).Sum();

        // Assert
        branches.ShouldBe(lookups);
        asked.ShouldBe(grants is { } limit ? Math.Min(limit + 1, 3) : 0);
        consumed.ShouldBe(2 * count);
        (await PostingTestModel.ReferencesAsync(index, writer, key)).ShouldBe(references);
        index.GetCounters(key).ShouldBe(new PostingCounters(count, count, count));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: Should refuse a posting without a document with and without memory for the references")]
    [InlineData(0, 4_000)]
    [InlineData(1, 4_000)]
    [InlineData(1, 1_999_998)]
    [InlineData(int.MaxValue, 4_000)]
    [InlineData(int.MaxValue, 4_001)]
    [InlineData(int.MaxValue, 1_999_998)]
    [InlineData(int.MaxValue, 0)]
    [InlineData(int.MaxValue, 2_000_001)]
    public async Task BulkBuild_PostingWithoutDocument_ShouldRefuseInput(int grants, int reference)
    {
        // Arrange: every reference from 1,000 to 2,000,000 that 1,000 divides, without 4,000.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var key = PostingTerm.EncodeKey("lost");
        var documents = Enumerable.Range(1, 2_000).Where(i => i != 4).Select(i => ((ulong)i * 1_000, 1));

        // Act
        var error = Should.Throw<IndexException>(() =>
            index.BulkBuild(writer, documents, [(key, (ulong)reference, default)], _ => grants-- > 0).ToArray());

        // Assert
        error.Message.ShouldContain("CK06108");
        index.GetCounters(key).ShouldBe(default(PostingCounters));
        index.GetDocumentLength(writer, 1_000).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: full dictionary leaves reach the disk with their batch, not with the installation")]
    public async Task BulkBuild_ManyTerms_ShouldWriteDictionaryLeavesWithTheirBatch()
    {
        // Arrange: one document's markers and 6,400 terms make 101 batches.
        const int terms = 6_400;
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var postings = Enumerable.Range(1, terms).Select(i => (new IndexKey(new byte[] { (byte)(i >> 8), (byte)i }), 1UL, ReadOnlyMemory<byte>.Empty));
        using var build = index.BulkBuild(PostingTestModel.View(10), [(1UL, terms)], postings).GetEnumerator();
        int empty = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);

        // Act
        for (int consumed = 0; consumed < terms + 1; consumed += build.Current) { build.MoveNext().ShouldBeTrue(); }
        int staged = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        build.MoveNext().ShouldBeFalse();
        int installed = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);

        // Assert
        (staged - empty).ShouldBeGreaterThan(20);
        (installed - staged).ShouldBeInRange(0, 2);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: seeded corpora agree with ordinary inserts before and after writes, undo and purge")]
    [InlineData(1626, 20_003, 0)]
    [InlineData(1626, 20_003, int.MaxValue)]
    [InlineData(1627, 461, 0)]
    [InlineData(1628, 509, 1)]
    public async Task BulkBuild_RandomDocumentsAndLaterMutations_ShouldMatchOrdinaryBuild(int seed, int count, int grants)
    {
        // Arrange
        var documents = MakeDocuments(seed, count);
        var writer = PostingTestModel.View(10);
        await using var ordinaryStorage = new IndexTestHarness();
        await using var bulkStorage = new IndexTestHarness();
        var (_, ordinary) = await PostingTestModel.CreateAsync(ordinaryStorage);
        var (_, bulk) = await PostingTestModel.CreateAsync(bulkStorage);
        int chunks = 0;
        foreach (var chunk in documents.Chunk(64))
        {
            using var bracket = ordinaryStorage.Storage.BeginTransaction();
            foreach (var doc in chunk)
            {
                await ordinary.InsertAsync(bracket, writer, doc.Reference, doc.Length, doc.Terms);
            }
            bracket.Commit();
            if (++chunks % 16 == 0) { ordinaryStorage.Storage.Checkpoint(); }
        }

        var sorted = documents.SelectMany(doc => doc.Terms.Select(term => (term.Term, doc.Reference, term.Payload)))
            .OrderBy(row => row.Term).ThenBy(row => row.Reference);

        // Act
        int consumed = 0;
        chunks = 0;
        foreach (int size in bulk.BulkBuild(writer, documents.Select(doc => (doc.Reference, doc.Length)), sorted, _ => grants-- > 0))
        {
            size.ShouldBeInRange(1, 64);
            consumed += size;
            if (++chunks % 16 == 0) { bulkStorage.Storage.Checkpoint(); }
        }
        // Assert
        consumed.ShouldBe(documents.Sum(doc => doc.Terms.Length + 1));
        var allReferences = documents.Select(doc => doc.Reference).Concat(Enumerable.Range(1, 100).Select(i => (ulong)i)).ToArray();
        var reader = PostingTestModel.View();
        await CompareReadersAsync(ordinary, bulk, reader, allReferences);
        var hot = PostingTerm.EncodeKey("hot");
        bulk.GetCounters(hot).ShouldBe(new PostingCounters(count - 1, count, documents.Sum(doc => (long)doc.Length)));
        var beforeWriter = PostingTestModel.View(0, 10);
        bulk.GetDocumentLength(beforeWriter, 0).ShouldBeNull();
        (await PostingTestModel.ReferencesAsync(bulk, beforeWriter, hot)).ShouldBeEmpty();

        // Act
        await MutateAsync(ordinaryStorage, ordinary, documents);
        await MutateAsync(bulkStorage, bulk, documents);

        // Assert
        await CompareReadersAsync(ordinary, bulk, reader, allReferences);
        // This snapshot sees the loaded versions and excludes the subsequent replacement and inserts.
        await CompareReadersAsync(ordinary, bulk, PostingTestModel.View(0, 11), [0, 1, documents[2].Reference, ulong.MaxValue]);
    }

    private static Document[] MakeDocuments(int seed, int count)
    {
        var random = new Random(seed);
        var hot = Enumerable.Range(1, 4).Select(i => PostingTerm.Encode(TextLexeme.Create("hot",
            [TextPosition.Create(i, (TextWeight)(i - 1))]))).ToArray();
        var accent = PostingTerm.Encode(TextLexeme.Create("éclair", [TextPosition.Create(2, TextWeight.A)]));
        var wide = PostingTerm.EncodeKey("wide");
        var singleton = PostingTerm.Encode(TextLexeme.Create("孤", [TextPosition.Create(1)]));
        var documents = new Document[count];
        for (int i = 0; i < count; i++)
        {
            ulong reference = i == count - 1 ? ulong.MaxValue : (ulong)i * 1024;
            if (i == count - 2) { documents[i] = new(reference, 0, []); continue; }
            List<PostingTerm> terms = [hot[random.Next(hot.Length)]];
            if (random.Next(13) == 0) { terms.Add(accent); }
            if (i < 256)
            {
                // Leave nine unused key values between neighbors in the multi-level dictionary.
                terms.Add(LongTerm(i * 10));
            }
            if (i == 0) { terms.Add(singleton); }
            // Four thousand maximum-width records overflow a 90%-full branch of 8 KiB leaves.
            if (i < 4_096 || random.Next(10) == 0)
            {
                var payload = new byte[PostingIndex.MaxPayloadLength];
                random.NextBytes(payload);
                terms.Add(new(wide, payload));
            }
            documents[i] = new(reference, terms.Count + random.Next(50), terms.OrderBy(term => term.Term).ToArray());
        }
        return documents;
    }

    private static PostingTerm LongTerm(int slot)
    {
        string spelling = new string('x', PostingIndex.MaxTermLength - 4) + slot.ToString("D4", CultureInfo.InvariantCulture);
        return new(PostingTerm.EncodeKey(spelling), default);
    }

    private static async Task MutateAsync(IndexTestHarness harness, PostingIndex index, Document[] documents)
    {
        var writer = PostingTestModel.View(20);
        PostingTerm[] replacement = [PostingTerm.Encode(TextLexeme.Create("hot", [TextPosition.Create(4)])),
            new(PostingTerm.EncodeKey("wide"), new byte[PostingIndex.MaxPayloadLength])];
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.DeleteAsync(bracket, writer, documents[0].Reference, documents[0].Terms);
            await index.InsertAsync(bracket, writer, documents[0].Reference, 2, replacement);
            await index.DeleteAsync(bracket, writer, documents[2].Reference, documents[2].Terms);
            bracket.Commit();
        }
        for (int start = 0; start < 96; start += 32)
        {
            using var bracket = harness.Storage.BeginTransaction();
            for (int i = start; i < start + 32; i++)
            {
                // The wide postings split the first slab. Eight new 1 KiB keys in each of twelve
                // existing key gaps also force dictionary leaf splits under the installed separators.
                var extra = LongTerm((i % 12) * 200 + i / 12 + 1);
                await index.InsertAsync(bracket, writer, (ulong)i + 1, 3, [replacement[0], replacement[1], extra]);
            }
            bracket.Commit();
        }
        using (var rollback = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(rollback, writer, 97, 2, replacement);
            await index.DeleteAsync(rollback, writer, documents[1].Reference, documents[1].Terms);
            rollback.Rollback();
        }
        PostingUndo inserted;
        PostingUndo deleted;
        using (var statement = harness.Storage.BeginTransaction())
        {
            inserted = await index.InsertAsync(statement, writer, 98, 2, replacement);
            deleted = await index.DeleteAsync(statement, writer, documents[1].Reference, documents[1].Terms);
            statement.Commit();
        }
        using (var undo = harness.Storage.BeginTransaction())
        {
            await index.UndoAsync(undo, deleted);
            await index.UndoAsync(undo, inserted);
            undo.Commit();
        }
        var aborted = PostingTestModel.View(30);
        using (var statement = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(statement, aborted, 99, 2, replacement);
            await index.DeleteAsync(statement, aborted, documents[3].Reference, documents[3].Terms);
            statement.Commit();
        }
        using var purge = harness.Storage.BeginTransaction();
        var purged = await harness.IndexManager.PurgeWritersAsync(purge, new HashSet<TransactionSequence> { new(30) });
        purge.Commit();
        purged.ShouldBe(2L + replacement.Length + documents[3].Terms.Length);
    }

    private static async Task CompareReadersAsync(PostingIndex ordinary, PostingIndex bulk, TransactionSnapshot snapshot,
        IEnumerable<ulong> references)
    {
        var keys = ordinary.EnumerateTerms(IndexKeyRange.All).ToArray();
        bulk.EnumerateTerms(IndexKeyRange.All).ShouldBe(keys);
        foreach (var key in keys.Append(PostingTerm.EncodeKey("absent")))
        {
            bulk.GetCounters(key).ShouldBe(ordinary.GetCounters(key));
            await using var expected = ordinary.OpenCursor(snapshot, key);
            await using var actual = bulk.OpenCursor(snapshot, key);
            while (await expected.MoveNextAsync())
            {
                (await actual.MoveNextAsync()).ShouldBeTrue();
                actual.CurrentEntryReference.ShouldBe(expected.CurrentEntryReference);
                actual.CurrentPayload.Span.SequenceEqual(expected.CurrentPayload.Span).ShouldBeTrue();
            }
            (await actual.MoveNextAsync()).ShouldBeFalse();
        }
        foreach (ulong reference in references)
        {
            bulk.GetDocumentLength(snapshot, reference).ShouldBe(ordinary.GetDocumentLength(snapshot, reference));
        }
        foreach (string expression in new[] { "hot & wide", "hot <-> éclair", "孤 | é:*" })
        {
            var query = TextQuery.ParseLiteral(expression);
            await using var expected = ordinary.OpenScan(snapshot, query, visitLimit: int.MaxValue);
            await using var actual = bulk.OpenScan(snapshot, query, visitLimit: int.MaxValue);
            while (await expected.MoveNextAsync())
            {
                (await actual.MoveNextAsync()).ShouldBeTrue();
                actual.CurrentEntryReference.ShouldBe(expected.CurrentEntryReference);
                actual.RequiresRecheck.ShouldBe(expected.RequiresRecheck);
            }
            (await actual.MoveNextAsync()).ShouldBeFalse();
            expected.StoppedAtBound.ShouldBeFalse();
            actual.StoppedAtBound.ShouldBeFalse();
        }
        var ranked = TextQuery.ParseLiteral("éclair | 孤");
        var top = ordinary.FindTopK(snapshot, ranked, 15, int.MaxValue, normalization: TextRankNormalization.DocumentLength);
        var bulkTop = bulk.FindTopK(snapshot, ranked, 15, int.MaxValue, normalization: TextRankNormalization.DocumentLength);
        top.StoppedAtBound.ShouldBeFalse();
        bulkTop.StoppedAtBound.ShouldBeFalse();
        top.Matches.ShouldNotBeEmpty();
        bulkTop.Matches.ShouldBe(top.Matches);
    }
}
