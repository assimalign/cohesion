using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

[DebuggerDisplay("Posting query plan")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingQueryPlan
{
    private readonly PostingIndex _index;
    private readonly TransactionSnapshot _snapshot;
    private readonly PostingQueryBudget _budget;
    private readonly List<Node> _nodes = [];
    private readonly Dictionary<IndexKey, PostingQueryTerm> _terms = [];
    private ulong _next;
    private bool _done;

    internal PostingQueryPlan(PostingIndex index, TransactionSnapshot snapshot, TextQuery query, PostingQueryBudget budget,
        int prefixTermLimit, int prefixVisitLimit, ulong startReference, CancellationToken token, bool ranked = false)
    {
        _index = index;
        _snapshot = snapshot;
        _budget = budget;
        _next = startReference;
        if (!budget.Reserve(4096)) { return; } // plan tables and one dictionary value/key read in flight
        AddNode(query.Root, false, true);
        for (int i = 0; i < _nodes.Count && !budget.StoppedAtBound; i++)
        {
            token.ThrowIfCancellationRequested();
            Node node = _nodes[i];
            TextQueryNode expression = node.Expression;
            bool positional = node.Positional || expression.Kind == TextQueryKind.Phrase;
            if (expression.Left is { } left) { node.Left = AddNode(left, positional, node.Eligible); }
            bool optional = expression.Kind == TextQueryKind.Optional;
            if (expression.Right is { } right && (!optional || ranked))
            {
                node.Right = AddNode(right, positional, node.Eligible && !optional);
            }
        }
        if (budget.StoppedAtBound) { return; }
        SelectDrivers(token);
        var operands = new Dictionary<(string, bool), List<PostingQueryTerm>>();
        for (int i = _nodes.Count - 1; i >= 0 && !budget.StoppedAtBound; i--)
        {
            token.ThrowIfCancellationRequested();
            Node node = _nodes[i];
            TextQueryNode expression = node.Expression;
            if (expression.Kind == TextQueryKind.Operand)
            {
                bool positions = node.Positional || expression.Weights != TextWeightMask.None;
                RequiresPositions |= node.Eligible && positions;
                var key = (expression.Text!, expression.IsPrefix);
                if (!operands.TryGetValue(key, out var terms))
                {
                    terms = Expand(expression, prefixTermLimit, prefixVisitLimit, token);
                    operands.Add(key, terms);
                }
                node.Terms = terms;
                node.Pivot = i;
                node.Cost = 0;
                foreach (PostingQueryTerm term in terms)
                {
                    token.ThrowIfCancellationRequested();
                    term.NeedsPositions |= ranked || positions;
                    node.Cost += Math.Min(term.PhysicalCount, long.MaxValue - node.Cost);
                }
            }
            else if (expression.Kind is TextQueryKind.And or TextQueryKind.Phrase or TextQueryKind.Optional)
            {
                Node lead = _nodes[node.Left];
                if (expression.Kind != TextQueryKind.Optional && _nodes[node.Right].Cost < lead.Cost)
                { lead = _nodes[node.Right]; }
                node.Pivot = lead.Pivot;
                node.Cost = lead.Cost;
            }
        }
    }

    internal bool RequiresPositions { get; }
    internal int NodeCount => _nodes.Count;

    private int AddNode(TextQueryNode expression, bool positional, bool eligible)
    {
        if (!_budget.Reserve(256L + 4L * (expression.Text?.Length ?? 0))) { return -1; }
        _nodes.Add(new Node(expression, positional, eligible));
        return _nodes.Count - 1;
    }

    private List<PostingQueryTerm> Expand(TextQueryNode operand, int termLimit, int visitLimit, CancellationToken token)
    {
        var terms = new List<PostingQueryTerm>();
        string text = operand.Text!;
        // TextQuery's value limit is larger than the store's key limit. Nothing in the
        // dictionary can equal or start with this complete operand.
        if (text.Length > PostingIndex.MaxTermLength || Encoding.UTF8.GetByteCount(text) > PostingIndex.MaxTermLength)
        { return terms; }
        IndexKey key = PostingTerm.EncodeKey(text);
        if (!operand.IsPrefix)
        {
            if (!_terms.TryGetValue(key, out var term))
            {
                if (!_budget.Visit()) { return terms; }
                term = GetTerm(key, _index.GetQueryPostingCount(key, _budget, token));
            }
            if (term is not null) { term.Text = operand.Text; terms.Add(term); }
            return terms;
        }

        // A nonempty UTF-8 spelling never ends in FF. Incrementing its last byte gives the
        // exclusive upper bound, including every possible opaque suffix in the dictionary.
        byte[] upper = key.Encoded.ToArray();
        upper[^1]++;
        IndexKey end = new(upper), next = key;
        for (int visits = 0; ; visits++)
        {
            token.ThrowIfCancellationRequested();
            if (visits == visitLimit) { throw new IndexException(ErrorMessages.PostingQueryPrefixLimit); }
            if (!_budget.Visit() || !_index.TryGetNextDictionaryTerm(next, visits == 0, end, false, out next, out long count, token, _budget))
            { break; }
            if (count == 0) { continue; }
            if (terms.Count == termLimit) { throw new IndexException(ErrorMessages.PostingQueryPrefixLimit); }
            if (!_budget.Reserve(32)) { break; }
            var term = GetTerm(next, count);
            if (term is null) { break; }
            terms.Add(term);
        }
        return terms;
    }

    private PostingQueryTerm? GetTerm(IndexKey key, long count)
    {
        if (_terms.TryGetValue(key, out var term)) { return term; }
        if (!_budget.Reserve(448L + 4L * key.Length)) { return null; }
        term = new PostingQueryTerm(key, count);
        _terms.Add(key, term);
        return term;
    }

    // A node is anchored when every document it could match must occur in a positive posting stream.
    // Negation (including positional complements) only filters candidates supplied by another node.
    // An OR needs both sides anchored, an intersection needs just one. Optional eligibility is its left child.
    private void SelectDrivers(CancellationToken token)
    {
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            Node node = _nodes[i];
            node.Anchored = node.Expression.Kind switch
            {
                TextQueryKind.Empty or TextQueryKind.Operand => true,
                TextQueryKind.And or TextQueryKind.Phrase => _nodes[node.Left].Anchored || _nodes[node.Right].Anchored,
                TextQueryKind.Or => _nodes[node.Left].Anchored && _nodes[node.Right].Anchored,
                TextQueryKind.Optional => _nodes[node.Left].Anchored,
                _ => false,
            };
        }
        if (!_nodes[0].Anchored) { throw new IndexException(ErrorMessages.PostingQueryUnanchored); }
        _nodes[0].Drive = true;
        foreach (var node in _nodes)
        {
            token.ThrowIfCancellationRequested();
            if (!node.Drive) { continue; }
            if (node.Left >= 0) { _nodes[node.Left].Drive = _nodes[node.Left].Anchored; }
            if (node.Right >= 0 && node.Expression.Kind != TextQueryKind.Optional)
            { _nodes[node.Right].Drive = _nodes[node.Right].Anchored; }
        }
    }

    internal bool TryNext(out ulong reference, CancellationToken token)
    {
        reference = default;
        if (_done || _budget.StoppedAtBound) { return false; }
        ulong target = _next;
        while (!_budget.StoppedAtBound)
        {
            token.ThrowIfCancellationRequested();
            // Lead a conjunction with its cheapest mandatory operand. Counts include other
            // snapshots' versions, so use the estimate for seek order only.
            if (_nodes[0].Pivot >= 0)
            {
                ulong? lead = FirstTerm(_nodes[_nodes[0].Pivot], target, token);
                if (!lead.HasValue) { return false; }
                target = lead.Value;
            }
            for (int i = _nodes.Count - 1; i >= 0; i--)
            {
                Node node = _nodes[i];
                if (!node.Drive) { continue; }
                node.Candidate = node.Expression.Kind switch
                {
                    TextQueryKind.Operand => FirstTerm(node, target, token),
                    TextQueryKind.Optional => _nodes[node.Left].Candidate,
                    TextQueryKind.Or => First(_nodes[node.Left].Candidate, _nodes[node.Right].Candidate),
                    TextQueryKind.And or TextQueryKind.Phrase => Intersection(node, target),
                    _ => null,
                };
            }
            if (_budget.StoppedAtBound || _nodes[0].Candidate is not { } candidate) { return false; }
            if (candidate > target) { target = candidate; continue; }
            reference = candidate;
            if (candidate == ulong.MaxValue) { _done = true; }
            else { _next = candidate + 1; }
            return true;
        }
        return false;
    }

    private ulong? Intersection(Node node, ulong target)
    {
        Node left = _nodes[node.Left], right = _nodes[node.Right];
        ulong? a = left.Anchored ? left.Candidate : target;
        ulong? b = right.Anchored ? right.Candidate : target;
        return a.HasValue && b.HasValue ? Math.Max(a.Value, b.Value) : null;
    }

    private ulong? FirstTerm(Node node, ulong target, CancellationToken token)
    {
        ulong? first = null;
        foreach (var term in node.Terms)
        {
            token.ThrowIfCancellationRequested();
            if (term.Advance(_index, _snapshot, target, _budget, token))
            {
                first = First(first, term.Current.Reference);
                if (first == target) { break; }
            }
            if (_budget.StoppedAtBound) { break; }
        }
        return first;
    }

    private static ulong? First(ulong? left, ulong? right) =>
        left.HasValue && right.HasValue ? Math.Min(left.Value, right.Value) : left ?? right;

    internal bool MatchesPresence(ulong reference, CancellationToken token)
    {
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            Node node = _nodes[i];
            if (!node.Eligible) { continue; }
            node.Matches = node.Expression.Kind switch
            {
                TextQueryKind.Operand => FirstTerm(node, reference, token) == reference,
                TextQueryKind.And => _nodes[node.Left].Matches && _nodes[node.Right].Matches,
                TextQueryKind.Or => _nodes[node.Left].Matches || _nodes[node.Right].Matches,
                TextQueryKind.Not => !_nodes[node.Left].Matches,
                TextQueryKind.Optional => _nodes[node.Left].Matches,
                _ => false,
            };
            if (_budget.StoppedAtBound) { return false; }
        }
        return _nodes[0].Matches;
    }

    internal TextVector? Project(ulong reference, CancellationToken token, out long reservedBytes)
    {
        reservedBytes = 0;
        long bytes = 1024 + 512L * NodeCount, positions = 0;
        foreach (PostingQueryTerm term in _terms.Values)
        {
            token.ThrowIfCancellationRequested();
            if (term.Advance(_index, _snapshot, reference, _budget, token) && term.IsAt(reference))
            {
                bytes += 640L + term.Key.Length * 4L;
                if (term.NeedsPositions) { positions += (term.Current.Payload.Length + 1) / 2; }
            }
            if (_budget.StoppedAtBound) { return null; }
        }
        // Includes text-vector construction and positional intermediates. A single occurrence
        // can be selected by every operand of a nested query. The rank call charges its own buffers.
        long bytesPerPosition = 128L + 24L * NodeCount;
        bytes = positions > (long.MaxValue - bytes) / bytesPerPosition
            ? long.MaxValue : bytes + positions * bytesPerPosition;
        if (!_budget.Reserve(bytes)) { return null; }
        reservedBytes = bytes;
        var lexemes = new List<TextLexeme>();
        foreach (PostingQueryTerm term in _terms.Values)
        {
            token.ThrowIfCancellationRequested();
            if (!term.IsAt(reference)) { continue; }
            string text = term.Text ??= PostingTextCodec.DecodeKey(_index, term.Key);
            lexemes.Add(term.NeedsPositions ? PostingTextCodec.Decode(_index, text, term.Current.Payload.Span) : TextLexeme.Create(text));
        }
        try { return TextVector.Create(lexemes); }
        catch (TextException) { throw _index.QueryCorruption(); }
    }

    [DebuggerDisplay("Posting query node")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class Node
    {
        internal Node(TextQueryNode expression, bool positional, bool eligible)
        {
            Expression = expression;
            Positional = positional;
            Eligible = eligible;
        }

        internal TextQueryNode Expression { get; }
        internal bool Positional { get; }
        internal bool Eligible { get; }
        internal int Left { get; set; } = -1;
        internal int Right { get; set; } = -1;
        internal int Pivot { get; set; } = -1;
        internal long Cost { get; set; } = long.MaxValue;
        internal IReadOnlyList<PostingQueryTerm> Terms { get; set; } = [];
        internal bool Anchored { get; set; }
        internal bool Drive { get; set; }
        internal bool Matches { get; set; }
        internal ulong? Candidate { get; set; }

        private sealed class DebugView
        {
            public DebugView(Node value) { _ = value; }
        }
    }

    private sealed class DebugView
    {
        public DebugView(PostingQueryPlan value) { _ = value; }
    }
}
