using System;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class PostingIndex
{
    private const TextRankNormalization lengthFlags =
        TextRankNormalization.LogDocumentLength | TextRankNormalization.DocumentLength;

    /// <summary>Finds the highest ranked matches in an index written using the full-text encoding.</summary>
    /// <param name="snapshot">The caller's snapshot, pinned for the whole search.</param>
    /// <param name="query">The query to match and rank.</param>
    /// <param name="k">Maximum number of returned entries. Zero skips enumeration.</param>
    /// <param name="visitLimit">Maximum visits across candidate enumeration and visible document-length reads.</param>
    /// <param name="memoryLimitBytes">Maximum charged workspace for the scan, ranking and returned entries.</param>
    /// <param name="prefixTermLimit">Maximum number of distinct dictionary terms per prefix.</param>
    /// <param name="prefixVisitLimit">Maximum dictionary visits allowed for prefix expansion.</param>
    /// <param name="normalization">Rank divisors. Unique-word divisors and cover-density document-length divisors are unavailable.</param>
    /// <param name="coverDensity">Use cover density when true, or frequency and proximity rank when false.</param>
    /// <param name="cancellationToken">Cancels during the scan and between scored entries.</param>
    /// <returns>Exact matches ordered by descending rank and ascending unsigned reference.
    /// A bound stop returns the best entries scored before the stop.</returns>
    /// <remarks>Ranking uses the text library's default weights. A length-normalized index must
    /// store document lengths computed by <see cref="PostingTerm.GetDocumentLength"/>.</remarks>
    /// <exception cref="ArgumentNullException">The snapshot or query is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A scan limit is invalid or k is negative.</exception>
    /// <exception cref="IndexException">A prefix limit was exceeded (CK06103), the query requires an
    /// unanchored negation (CK06104), or the requested normalization is unavailable (CK06105).</exception>
    /// <exception cref="IndexCorruptionException">A visible posting contains invalid full-text data.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ((ulong EntryReference, float Rank, bool RequiresRecheck)[] Matches, bool StoppedAtBound) FindTopK(
        TransactionSnapshot snapshot, TextQuery query, int k, int visitLimit = 100_000,
        long memoryLimitBytes = 8 * 1024 * 1024, int prefixTermLimit = 128, int prefixVisitLimit = 1024,
        TextRankNormalization normalization = TextRankNormalization.None, bool coverDensity = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(k);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(visitLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryLimitBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(prefixTermLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(prefixVisitLimit);
        cancellationToken.ThrowIfCancellationRequested();
        if ((normalization & (TextRankNormalization.UniqueWordCount | TextRankNormalization.LogUniqueWordCount)) != 0 ||
            (coverDensity && (normalization & lengthFlags) != 0))
        {
            throw new IndexException(ErrorMessages.PostingQueryNormalization);
        }
        if (k == 0) { return ([], false); }

        var scan = new PostingQueryScan(this, snapshot, query, visitLimit, memoryLimitBytes, prefixTermLimit,
            prefixVisitLimit, 0, ranked: true, cancellationToken);
        try
        {
            // Reserve for heap growth, its copy at resize, and the returned tuple array.
            if (!scan.Budget.Reserve(256L + 64L * k)) { return ([], true); }
            var heap = new NearestNeighborHeap(k);
            while (scan.TryMoveNext(cancellationToken))
            {
                var vector = scan.Vector;
                int projectedLength = PostingTerm.GetDocumentLength(vector);
                // TextRanking needs operand lists and optional-clause matcher stacks. Cover
                // density can additionally associate each retained position with every operand.
                long rankBytes = 2048L + 512L * scan.NodeCount +
                    (coverDensity ? 96L : 32L) * scan.NodeCount * projectedLength;
                if (!scan.Budget.Reserve(rankBytes)) { break; }
                try
                {
                    float rank;
                    if (coverDensity) { rank = query.RankCoverDensity(vector, normalization); }
                    else if ((normalization & lengthFlags) == 0) { rank = query.Rank(vector, normalization); }
                    else
                    {
                        if (!scan.TryGetDocumentLength(cancellationToken, out int length)) { break; }
                        if (length < projectedLength || length == 0) { throw QueryCorruption(); }
                        rank = NormalizeLength(query.Rank(vector), length, normalization);
                    }

                    // Promotion of a float to double is exact. Negation allows the existing
                    // ascending-distance heap to retain the highest rank with the same tie order.
                    heap.Consider((scan.CurrentEntryReference, -(double)rank));
                }
                finally { scan.Budget.Release(rankBytes); }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var ordered = heap.Finish().Span;
            var matches = new (ulong EntryReference, float Rank, bool RequiresRecheck)[ordered.Length];
            for (int i = 0; i < matches.Length; i++)
            {
                matches[i] = (ordered[i].EntryReference, (float)-ordered[i].Distance, false);
            }
            return (matches, scan.StoppedAtBound);
        }
        finally { scan.Release(); }
    }

    // Frequency rank stores the result back into a float after each divisor.
    // Applying these in TextRanking's order preserves its rounding for all flag combinations.
    private static float NormalizeLength(float rank, int length, TextRankNormalization normalization)
    {
        if ((normalization & TextRankNormalization.LogDocumentLength) != 0)
        {
            rank = (float)(rank / (Math.Log(length + 1d) / Math.Log(2d)));
        }
        if ((normalization & TextRankNormalization.DocumentLength) != 0) { rank /= length; }
        if ((normalization & TextRankNormalization.RankPlusOne) != 0) { rank /= rank + 1f; }
        return rank;
    }
}
