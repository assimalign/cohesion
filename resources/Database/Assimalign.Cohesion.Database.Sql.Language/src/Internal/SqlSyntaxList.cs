using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

// Collection expressions in the grammar (including recovery nodes) follow
// the same ownership rule as lists whose length depends on the input.
internal static class SqlSyntaxList
{
    internal static SqlSyntaxList<T> Create<T>(ReadOnlySpan<T> items) => SqlSyntaxList<T>.Copy(items);
}

[CollectionBuilder(typeof(SqlSyntaxList), nameof(SqlSyntaxList.Create))]
[DebuggerDisplay("Count = {Count}")]
internal sealed class SqlSyntaxList<T> : IReadOnlyList<T>, IList<T>
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private T[] _items;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private bool _published;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private bool _extended;

    private SqlSyntaxList(T[] items, int count)
    {
        _items = items;
        Count = count;
    }

    internal static SqlSyntaxList<T> Empty { get; } = new([], 0);

    internal static SqlSyntaxList<T> Copy(ReadOnlySpan<T> items) =>
        items.IsEmpty ? Empty : new SqlSyntaxList<T>(items.ToArray(), items.Length);

    public int Count { get; private set; }

    public T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            return _items[index];
        }
    }

    // LINQ can compare two IList<T> sources by index. Only the published prefix
    // participates in searches and copies, even when a continuation shares storage.
    bool ICollection<T>.IsReadOnly => true;

    T IList<T>.this[int index]
    {
        get => this[index];
        set => throw ReadOnlyError();
    }

    int IList<T>.IndexOf(T item) => Array.IndexOf(_items, item, 0, Count);
    bool ICollection<T>.Contains(T item) => Array.IndexOf(_items, item, 0, Count) >= 0;
    void ICollection<T>.CopyTo(T[] array, int arrayIndex) => Array.Copy(_items, 0, array, arrayIndex, Count);

    void IList<T>.Insert(int index, T item) => throw ReadOnlyError();
    void IList<T>.RemoveAt(int index) => throw ReadOnlyError();
    void ICollection<T>.Add(T item) => throw ReadOnlyError();
    bool ICollection<T>.Remove(T item) => throw ReadOnlyError();
    void ICollection<T>.Clear() => throw ReadOnlyError();

    private static NotSupportedException ReadOnlyError() => new(ErrorMessages.SyntaxListReadOnly);

    public ArraySegment<T>.Enumerator GetEnumerator() => new ArraySegment<T>(_items, 0, Count).GetEnumerator();

    IEnumerator<T> IEnumerable<T>.GetEnumerator() =>
        Count == 0 ? ((IEnumerable<T>)Array.Empty<T>()).GetEnumerator() : GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();

    internal struct Builder
    {
        // Keep the first four entries inline. Short lists need one exact-sized
        // array, and longer lists can skip the first array of a doubling buffer.
        private const int inlineCapacity = 4;

        [InlineArray(inlineCapacity)]
        private struct Buffer
        {
            [DebuggerBrowsable(DebuggerBrowsableState.Never)]
            private T _first;
        }

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        private Buffer _buffer;
        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        private int _count;
        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        private SqlSyntaxList<T>? _pending;

        // A merged logical chain can append beyond its opening chain's fixed
        // prefix. Only one continuation may use those spare slots.
        internal Builder(SqlSyntaxList<T> prefix)
        {
            this = default;
            if (prefix.Count <= inlineCapacity)
            {
                prefix._items.AsSpan(0, prefix.Count).CopyTo(_buffer);
                _count = prefix.Count;
                return;
            }
            var items = prefix._extended ? prefix._items[..prefix.Count] : prefix._items;
            prefix._extended = true;
            _pending = new SqlSyntaxList<T>(items, prefix.Count);
        }

        internal readonly int Count => _pending?.Count ?? _count;
        internal readonly T this[int index] => _pending is null ? _buffer[index] : _pending[index];

        internal void Add(T item, int maximumCapacity = int.MaxValue)
        {
            // A copy of the builder can outlive Build, but may never write
            // through to an already published list.
            if (_pending?._published == true) { this = default; }
            if (_pending is null)
            {
                if (_count < inlineCapacity)
                {
                    _buffer[_count++] = item;
                    return;
                }
                _pending = new SqlSyntaxList<T>(new T[2 * inlineCapacity], _count);
                _buffer[..].CopyTo(_pending._items);
            }
            if (_pending.Count == _pending._items.Length)
            {
                int capacity = (int)Math.Min(2L * _pending.Count, Math.Min(maximumCapacity, Array.MaxLength));
                Array.Resize(ref _pending._items, capacity);
            }
            _pending._items[_pending.Count++] = item;
        }

        internal SqlSyntaxList<T> Build()
        {
            var result = _pending ?? Copy(_buffer[.._count]);
            if (_pending is not null) { result._published = true; }
            this = default;
            return result;
        }
    }
}
