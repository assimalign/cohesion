using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

/// <summary>The reference model keeps whole document versions with independent commit sets for each reader.</summary>
internal sealed class PostingOracle
{
    internal sealed record Version(ulong Reference, int Length, PostingTerm[] Terms, ulong Writer, ulong Deleter);
    internal sealed record View(TransactionSnapshot Snapshot, HashSet<ulong> Committed)
    {
        internal bool Sees(ulong stamp) => Snapshot.Owner.Value == stamp || Committed.Contains(stamp);
    }

    internal List<Version> Versions { get; } = [];
    internal HashSet<ulong> Committed { get; } = [];

    internal View Capture(ulong owner, ulong next, params ulong[] active)
        => new(PostingTestModel.View(owner, next, active), [.. Committed]);

    internal async Task CheckAsync(PostingIndex index, View view, int termCount)
    {
        // Determine visibility from the captured commit set, independently of TransactionSnapshot.IsVisible.
        var visible = Versions.Where(v => view.Sees(v.Writer) && (v.Deleter == 0 || !view.Sees(v.Deleter)))
            .OrderBy(v => v.Reference).ToList();
        visible.Select(v => v.Reference).Distinct().Count().ShouldBe(visible.Count);
        foreach (var group in Versions.GroupBy(version => version.Reference))
        {
            index.GetDocumentLength(view.Snapshot, group.Key).ShouldBe(visible.Find(doc => doc.Reference == group.Key)?.Length);
        }
        index.GetDocumentLength(view.Snapshot, ulong.MaxValue).ShouldBeNull();

        var expectedTerms = new List<IndexKey>();
        for (int term = 0; term < termCount; term++)
        {
            var key = IndexKey.FromInt64(term);
            var counters = index.GetCounters(key);
            long count = Versions.LongCount(doc => doc.Terms.Any(t => t.Term.Equals(key)));
            counters.PostingCount.ShouldBe(count);
            counters.EntryCount.ShouldBe((long)Versions.Count);
            counters.TotalDocumentLength.ShouldBe(Versions.Sum(doc => (long)doc.Length));
            if (count > 0) { expectedTerms.Add(key); }

            await using var cursor = index.OpenCursor(view.Snapshot, key);
            foreach (var doc in visible)
            {
                foreach (var posting in doc.Terms.Where(posting => posting.Term.Equals(key)))
                {
                    (await cursor.MoveNextAsync()).ShouldBeTrue();
                    cursor.CurrentEntryReference.ShouldBe(doc.Reference);
                    cursor.CurrentPayload.ToArray().ShouldBe(posting.Payload.ToArray());
                }
            }
            (await cursor.MoveNextAsync()).ShouldBeFalse();
        }
        index.EnumerateTerms(IndexKeyRange.All).ToArray().ShouldBe(expectedTerms);
    }
}
