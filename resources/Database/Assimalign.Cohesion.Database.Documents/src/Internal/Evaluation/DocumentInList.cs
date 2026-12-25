using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// The values of one IN list. A statement reads a list once: each document then costs one lookup
// instead of a walk over the list, and an index path seeks the scalar values.
[DebuggerDisplay("Scalars = {Scalars.Length}, Composites = {Composites.Count}")]
[DebuggerTypeProxy(typeof(DocumentInList.DebugView))]
internal sealed class DocumentInList
{
    private readonly HashSet<object> _scalars;

    public DocumentInList(HashSet<object> scalars, IReadOnlyList<JsonElement> composites, bool hasNull, bool hasMissing)
    {
        _scalars = scalars;
        Scalars = [.. scalars];
        Array.Sort(Scalars, CompareKeys);
        Composites = composites;
        HasNull = hasNull;
        HasMissing = hasMissing;
    }

    // The distinct Boolean, decimal and string values, in the order an index keeps its keys.
    public object[] Scalars { get; }

    // Arrays and objects compare member by member and have no complete index key.
    public IReadOnlyList<JsonElement> Composites { get; }

    public bool HasNull { get; }

    public bool HasMissing { get; }

    public bool Contains(object scalar) => _scalars.Contains(scalar);

    private static int CompareKeys(object left, object right) => (left, right) switch
    {
        (bool a, bool b) => a.CompareTo(b),
        (decimal a, decimal b) => a.CompareTo(b),
        (string a, string b) => string.CompareOrdinal(a, b),
        _ => Rank(left).CompareTo(Rank(right)),
    };

    private static int Rank(object value) => value switch
    {
        bool => 0,
        decimal => 1,
        _ => 2,
    };

    private sealed class DebugView
    {
        private readonly DocumentInList _list;

        public DebugView(DocumentInList list)
        {
            _list = list;
        }

        public object[] Scalars => _list.Scalars;

        public IReadOnlyList<JsonElement> Composites => _list.Composites;

        public bool HasNull => _list.HasNull;

        public bool HasMissing => _list.HasMissing;
    }
}
