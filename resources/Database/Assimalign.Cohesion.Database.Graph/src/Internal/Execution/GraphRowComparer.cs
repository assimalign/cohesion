using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>Compares the complete projected tuple for duplicate elimination.</summary>
[DebuggerDisplay("GraphRowComparer")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class GraphRowComparer : IEqualityComparer<object?[]>
{
    private readonly GraphValueComparer _values;

    internal GraphRowComparer(GraphQueryMemory? memory)
    {
        _values = new(memory);
    }

    public bool Equals(object?[]? left, object?[]? right)
    {
        if (ReferenceEquals(left, right)) { return true; }
        if (left is null || right is null || left.Length != right.Length) { return false; }
        for (int i = 0; i < left.Length; i++)
        { if (!_values.Equals(left[i], right[i])) { return false; } }
        return true;
    }

    public int GetHashCode(object?[] row)
    {
        var hash = new HashCode();
        foreach (var value in row) { hash.Add(_values.GetHashCode(value)); }
        return hash.ToHashCode();
    }

    private sealed class DebugView
    {
        public DebugView(GraphRowComparer value)
        {
            _ = value;
        }
    }
}
