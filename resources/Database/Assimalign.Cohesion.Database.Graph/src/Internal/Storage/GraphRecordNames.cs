using System;
using System.Diagnostics;
using System.Text;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Shares the strings of the labels, relationship types and property names that the records of one database repeat.
/// </summary>
/// <remarks>
/// A slot holds the last short name that was read for it. Two names of one slot replace each other, which costs a
/// string each time and nothing else, so the readers of a database use it without a lock.
/// </remarks>
[DebuggerDisplay("GraphRecordNames")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class GraphRecordNames
{
    private const int slots = 256;
    private const int longest = 64;
    private readonly string?[] _names = new string?[slots];

    /// <summary>
    /// Reads a name.
    /// </summary>
    /// <param name="bytes">The name in UTF-8.</param>
    /// <returns>The shared string, or a new one for a long name and for a name with a character outside ASCII.</returns>
    internal string Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > longest) { return GraphRecordReader.Text(bytes); }
        uint hash = 2166136261;
        foreach (byte part in bytes) { hash = (hash ^ part) * 16777619; }
        ref string? slot = ref _names[(hash ^ (hash >> 16)) % slots];
        string? shared = slot;
        if (shared is not null && Ascii.Equals(bytes, shared)) { return shared; }
        return slot = GraphRecordReader.Text(bytes);
    }

    private sealed class DebugView
    {
        public DebugView(GraphRecordNames value)
        {
            _ = value;
        }
    }
}
