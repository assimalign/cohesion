using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingEmptyTermTests
{
    private const ulong writer = 10;
    private const ulong deleter = 20;
    private const ulong owner = PostingTestModel.Owner;

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a prune returns every page of terms that no document contains any more (#1626)")]
    [InlineData(1, 3, 0)]
    [InlineData(1, 1200, 0)]
    [InlineData(700, 1, 1)]
    public async Task PruneAsync_EveryDocumentRemoved_ShouldReturnEveryPageOfItsTerms(int terms, int documents, int dictionaryHeight)
    {
        // Arrange: the marker of each document is a term of its own and follows the same rule.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        int empty = Pages(harness);
        var words = Enumerable.Range(0, terms).Select(term => Word(term, documents == 1 ? 0 : 520)).ToArray();
        await InsertAsync(harness, index, writer, documents, words);
        await DeleteAsync(harness, index, deleter, documents, words);
        int full = Pages(harness);

        // Act: one reader can still need every posting.
        await PruneToEndAsync(harness, index, deleter);

        // Assert
        Pages(harness).ShouldBe(full);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(0, deleter), words[0].Term)).Count.ShouldBe(documents);

        // Act: nobody needs a posting.
        await PruneToEndAsync(harness, index, deleter + 1);

        // Assert: a tree keeps the way from its root to one leaf, as an index of any kind does.
        Pages(harness).ShouldBe(empty + dictionaryHeight);
        full.ShouldBeGreaterThanOrEqualTo(empty + dictionaryHeight);
        index.GetCounters(words[0].Term).ShouldBe(new PostingCounters(0, 0, 0));
        index.EnumerateTerms(IndexKeyRange.All).ShouldBeEmpty();
        long journal = harness.Storage.Journal.Length;
        await PruneToEndAsync(harness, index, deleter + 1);
        harness.Storage.Journal.Length.ShouldBe(journal);

        // Act: the same terms come back.
        await InsertAsync(harness, index, 30, documents, words);

        // Assert
        foreach (var word in new[] { words[0], words[^1] })
        {
            (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe(References(documents));
        }
        index.GetCounters(words[^1].Term).ShouldBe(new PostingCounters(documents, documents, documents));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a prune returns the pages of a large emptied term in small steps, and the term can be used between two of them (#1626)")]
    public async Task PruneLeaf_LargeEmptiedTerm_ShouldReturnItsPagesInBoundedSteps()
    {
        // Arrange: other documents keep a second term alive.
        const int documents = 1200;
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = Word(1, 520);
        var other = Word(2, 0);
        await InsertAsync(harness, index, writer, documents, [word]);
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(bracket, PostingTestModel.View(writer), 5000, 1, [other]);
            bracket.Commit();
        }
        await DeleteAsync(harness, index, deleter, documents, [word]);
        int full = Pages(harness);

        // Act: stop when the first pages are back in the storage.
        int smallest = int.MaxValue, largest = 0, steps = 0;
        while (Pages(harness) == full) { index.PruneLeaf(new(deleter + 1), CancellationToken.None); }
        int left = Pages(harness);
        (full - left).ShouldBe(PostingTree.ReleaseLimit);
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(bracket, PostingTestModel.View(30), 7, 1, [word]);
            bracket.Commit();
        }

        // Assert: the new posting uses a page of the emptied term.
        Pages(harness).ShouldBe(left);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe([7UL]);
        await PruneToEndAsync(harness, index, deleter + 1);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe([7UL]);

        // Act: the last posting goes as well.
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.DeleteAsync(bracket, PostingTestModel.View(40), 7, [word]);
            bracket.Commit();
        }
        for (bool completed = false; !completed;)
        {
            int before = Pages(harness);
            (_, completed) = index.PruneLeaf(new(41), CancellationToken.None);
            int returned = before - Pages(harness);
            if (returned == 0) { continue; }
            steps++;
            smallest = Math.Min(smallest, returned);
            largest = Math.Max(largest, returned);
        }

        // Assert: the last step returns the rest of the chain and the root page.
        steps.ShouldBeGreaterThan(2);
        smallest.ShouldBeGreaterThan(0);
        largest.ShouldBeLessThanOrEqualTo(PostingTree.ReleaseLimit + 1);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBeEmpty();
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), other.Term)).ShouldBe([5000UL]);
        index.EnumerateTerms(IndexKeyRange.All).ShouldBe([other.Term]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a prune keeps what the undo of an open writer still needs, and drops it when the writer has ended (#1626)")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PruneAsync_UndoOfOpenWriter_ShouldStayHarmlessUntilTheWriterEnded(bool sharedTerm, bool deletes)
    {
        // Arrange: writer 30 rolled one statement back and stays open. Its term is empty or
        // has a posting of an older writer.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = Word(1, 8);
        ulong[] older = sharedTerm ? [4UL] : [];
        if (sharedTerm) { await StatementAsync(harness, index, writer, 4, word); }
        ulong reference = deletes ? 4UL : 5UL;
        var first = await StatementAsync(harness, index, 30, reference, word, deletes);
        await UndoAsync(harness, index, first);

        // Act: the oldest writer that a prune must respect is writer 30.
        await PruneToEndAsync(harness, index, 30);
        var second = await StatementAsync(harness, index, 30, reference, word, deletes);
        await UndoAsync(harness, index, first);

        // Assert: the receipt of the first statement does not undo the second one.
        ulong[] expected = deletes ? [] : [.. older, 5UL];
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe(expected);
        await UndoAsync(harness, index, second);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe(older);

        // Act
        long journal = harness.Storage.Journal.Length;
        await PruneToEndAsync(harness, index, 30);
        long kept = harness.Storage.Journal.Length;
        await PruneToEndAsync(harness, index, 31);
        long dropped = harness.Storage.Journal.Length;
        await PruneToEndAsync(harness, index, 31);

        // Assert: only the pass after the writer's end has something to do.
        kept.ShouldBe(journal);
        dropped.ShouldBeGreaterThan(kept);
        harness.Storage.Journal.Length.ShouldBe(dropped);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe(older);
        await StatementAsync(harness, index, 40, 6, word);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe([.. older, 6UL]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a prune waits for the newest of two writers that rolled a statement back in one term (#1626)")]
    public async Task PruneAsync_UndoOfTwoOpenWriters_ShouldWaitForTheNewest()
    {
        // Arrange: the older writer rolls its statement back last and ends.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = Word(1, 8);
        var first = await StatementAsync(harness, index, 35, 5, word);
        var older = await StatementAsync(harness, index, 30, 6, word);
        await UndoAsync(harness, index, first);
        var second = await StatementAsync(harness, index, 35, 5, word);
        await UndoAsync(harness, index, second);
        await UndoAsync(harness, index, older);

        // Act
        await PruneToEndAsync(harness, index, 31);
        await StatementAsync(harness, index, 35, 5, word);
        await UndoAsync(harness, index, first);
        await UndoAsync(harness, index, second);

        // Assert: neither receipt of writer 35 undoes its third statement.
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe([5UL]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a purge leaves an emptied term to the next prune (#1626)")]
    public async Task PurgeWritersAsync_OnlyPostingsOfAnAbortedWriter_ShouldLeaveTheTermToThePrune()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        int empty = Pages(harness);
        var word = Word(1, 520);
        await InsertAsync(harness, index, writer, 200, [word]);
        int full = Pages(harness);

        // Act
        using (var repair = harness.Storage.BeginTransaction())
        {
            await harness.IndexManager.PurgeWritersAsync(repair, new HashSet<TransactionSequence> { new(writer) });
            repair.Commit();
        }

        // Assert
        Pages(harness).ShouldBe(full);
        index.GetCounters(word.Term).ShouldBe(new PostingCounters(0, 0, 0));
        await PruneToEndAsync(harness, index, writer);
        Pages(harness).ShouldBe(empty);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a cursor that waits in a term ends cleanly when the prune removes the term (#1626)")]
    public async Task MoveNextAsync_TermRemovedBetweenTwoReads_ShouldEnd()
    {
        // Arrange: the second cursor stands behind its first batch. Its snapshot sees no other posting.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = Word(1, 520);
        await InsertAsync(harness, index, writer, 400, [word]);
        await using var waiting = index.OpenCursor(PostingTestModel.View(), word.Term);
        await using var started = index.OpenCursor(PostingTestModel.View(0, deleter), word.Term);
        (await started.MoveNextAsync()).ShouldBeTrue();
        await DeleteAsync(harness, index, deleter, 400, [word]);

        // Act
        await PruneToEndAsync(harness, index, deleter + 1);

        // Assert
        (await waiting.MoveNextAsync()).ShouldBeFalse();
        while (await started.MoveNextAsync()) { started.CurrentEntryReference.ShouldBeLessThan(400UL); }
        await InsertAsync(harness, index, 30, 3, [word]);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe(References(3));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a prune starts a term at its first posting when another handle removed the term it had stopped in (#1626)")]
    public async Task PruneLeaf_TermRemovedByAnotherHandle_ShouldStartTheNextTermAtItsFirstPosting()
    {
        // Arrange: the first handle stops in the middle of the first term.
        const int documents = 400;
        await using var harness = new IndexTestHarness();
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var otherManager = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = harness.Storage,
            TransactionSource = harness.GetStorageTransaction,
            LockManager = harness.LockManager,
        });
        PostingIndexManager.Create(otherManager, manager.ExportRegistrations()).TryGetIndex(owner, PostingTestModel.Name, out var other).ShouldBeTrue();
        var gone = Word(1, 520);
        var next = Word(2, 520);
        await InsertAsync(harness, index, writer, documents, [gone, next]);
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(bracket, PostingTestModel.View(writer), 5000, 1, [next]);
            bracket.Commit();
        }
        await DeleteAsync(harness, index, deleter, documents, [gone, next]);
        while (index.GetCounters(gone.Term).PostingCount > documents / 2) { index.PruneLeaf(new(deleter + 1), CancellationToken.None); }

        // Act: the other handle finishes, and the second term gets postings to remove again.
        for (bool completed = false; !completed;) { (_, completed) = other!.PruneLeaf(new(deleter + 1), CancellationToken.None); }
        index.GetCounters(gone.Term).PostingCount.ShouldBe(0);
        await InsertAsync(harness, index, 30, documents, [next]);
        await DeleteAsync(harness, index, 40, documents, [next]);
        for (bool completed = false; !completed;) { (_, completed) = index.PruneLeaf(new(41), CancellationToken.None); }

        // Assert: this one pass reached every posting of the second term.
        index.GetCounters(next.Term).PostingCount.ShouldBe(1);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), next.Term)).ShouldBe([5000UL]);
    }

    private static int Pages(IndexTestHarness harness) => harness.Storage.GetOwnerIndexPageCount(owner);

    private static ulong[] References(int documents) => [.. Enumerable.Range(0, documents).Select(value => (ulong)value)];

    // Long words fill several dictionary leaves with few terms.
    private static PostingTerm Word(int term, int payload)
        => new(new IndexKey(Encoding.UTF8.GetBytes(term.ToString("D4") + new string('x', 200))), new byte[payload]);

    private static async Task InsertAsync(IndexTestHarness harness, PostingIndex index, ulong transaction, int documents, PostingTerm[] words)
    {
        using var bracket = harness.Storage.BeginTransaction();
        foreach (ulong reference in References(documents)) { await index.InsertAsync(bracket, PostingTestModel.View(transaction), reference, 1, words); }
        bracket.Commit();
    }

    private static async Task DeleteAsync(IndexTestHarness harness, PostingIndex index, ulong transaction, int documents, PostingTerm[] words)
    {
        using var bracket = harness.Storage.BeginTransaction();
        foreach (ulong reference in References(documents)) { await index.DeleteAsync(bracket, PostingTestModel.View(transaction), reference, words); }
        bracket.Commit();
    }

    private static async Task<PostingUndo> StatementAsync(IndexTestHarness harness, PostingIndex index, ulong transaction, ulong reference,
        PostingTerm word, bool delete = false)
    {
        using var bracket = harness.Storage.BeginTransaction();
        var view = PostingTestModel.View(transaction);
        var receipt = delete ? await index.DeleteAsync(bracket, view, reference, [word]) : await index.InsertAsync(bracket, view, reference, 1, [word]);
        bracket.Commit();
        return receipt;
    }

    private static async Task UndoAsync(IndexTestHarness harness, PostingIndex index, PostingUndo receipt)
    {
        using var bracket = harness.Storage.BeginTransaction();
        await index.UndoAsync(bracket, receipt);
        bracket.Commit();
    }

    // One pass that starts at the first term.
    private static async Task PruneToEndAsync(IndexTestHarness harness, PostingIndex index, ulong bound)
    {
        long completed = index.CompletedPrunePasses;
        while (index.CompletedPrunePasses == completed) { await harness.IndexManager.PruneAsync(new(bound), CancellationToken.None); }
    }
}
