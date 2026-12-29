using System;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// One entry read from a B-tree leaf. Its bytes remain valid after the read latch is released.
/// </summary>
/// <param name="EntryReference">The opaque reference supplied by the caller.</param>
/// <param name="Version">The writer and step of the entry.</param>
/// <param name="Payload">An owned copy of the payload, empty for a mapping without one.</param>
public readonly record struct BTreeEntry(ulong EntryReference, BTreeEntryVersion Version, ReadOnlyMemory<byte> Payload);
