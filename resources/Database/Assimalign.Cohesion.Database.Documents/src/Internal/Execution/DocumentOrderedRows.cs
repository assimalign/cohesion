using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// The rows of an ORDER BY: all of them, or only as many as the page can still need.
/// </summary>
/// <remarks>
/// Rows with equal keys keep the order in which they arrived, or have the order of their ids when they are added with one.
/// </remarks>
/// <typeparam name="TRow">A row without its keys.</typeparam>
[DebuggerDisplay("Count = {Count}")]
[DebuggerTypeProxy(typeof(DocumentOrderedRows<>.DebugView))]
internal sealed class DocumentOrderedRows<TRow>
{
    private readonly IReadOnlyList<OqlOrdering> _ordering;
    private readonly int _capacity;
    private readonly Action? _comparing;
    private readonly List<(TRow Row, Position Position)> _rows = [];

    // The last row of the page is at the root, where a better row replaces it. Null keeps every row.
    private readonly PriorityQueue<TRow, Position>? _page;
    private long _arrived;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentOrderedRows{TRow}"/> class.
    /// </summary>
    /// <param name="ordering">The terms of the ORDER BY.</param>
    /// <param name="capacity">The number of rows to keep, or null for all of them.</param>
    /// <param name="comparing">Runs before each comparison, or null.</param>
    public DocumentOrderedRows(IReadOnlyList<OqlOrdering> ordering, int? capacity, Action? comparing = null)
    {
        _ordering = ordering;
        _capacity = capacity ?? int.MaxValue;
        _comparing = comparing;
        if (capacity is not null) { _page = new(Comparer<Position>.Create((left, right) => Compare(right, left))); }
    }

    public int Count => _page?.Count ?? _rows.Count;

    /// <summary>
    /// Gets whether a row with these keys belongs to the rows to keep, as far as they are known.
    /// </summary>
    public bool Admits(object?[] keys, string? id = null)
        => _page is null || _page.Count < _capacity ||
            _page.TryPeek(out _, out var last) && Compare(new Position(keys, id, _arrived), last) < 0;

    /// <summary>
    /// Removes the last row when there is no room for another one.
    /// </summary>
    public bool TryRemoveLast([MaybeNullWhen(false)] out TRow row)
    {
        row = default;
        return _page is not null && _page.Count >= _capacity && _page.TryDequeue(out row, out _);
    }

    public void Add(TRow row, object?[] keys, string? id = null)
    {
        var position = new Position(keys, id, _arrived++);
        if (_page is null) { _rows.Add((row, position)); }
        else { _page.Enqueue(row, position); }
    }

    public void Clear()
    {
        _rows.Clear();
        _page?.Clear();
    }

    /// <summary>
    /// Takes the rows out in their order.
    /// </summary>
    public List<TRow> ToOrderedList()
    {
        if (_page is not null)
        {
            var page = new TRow[_page.Count];
            for (int index = page.Length - 1; index >= 0; index--) { page[index] = _page.Dequeue(); }
            return [.. page];
        }
        try
        {
            _rows.Sort((left, right) => Compare(left.Position, right.Position));
        }
        catch (InvalidOperationException error) when (error.InnerException is { } failure)
        {
            // Sort wraps what a comparison throws. The statement reports its own failure.
            ExceptionDispatchInfo.Throw(failure);
        }
        return _rows.ConvertAll(entry => entry.Row);
    }

    private int Compare(Position left, Position right)
    {
        _comparing?.Invoke();
        for (int index = 0; index < _ordering.Count; index++)
        {
            int comparison = DocumentExpressionEvaluator.CompareOrdered(left.Keys[index], right.Keys[index], _ordering[index]);
            if (comparison != 0) { return comparison; }
        }
        int order = string.CompareOrdinal(left.Id, right.Id);
        return order != 0 ? order : left.Arrival.CompareTo(right.Arrival);
    }

    private readonly record struct Position(object?[] Keys, string? Id, long Arrival);

    private sealed class DebugView
    {
        private readonly DocumentOrderedRows<TRow> _target;

        public DebugView(DocumentOrderedRows<TRow> value)
        {
            _target = value;
        }

        public int Count => _target.Count;
    }
}
