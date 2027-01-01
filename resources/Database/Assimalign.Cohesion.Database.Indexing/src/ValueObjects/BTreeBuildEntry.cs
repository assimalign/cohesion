using System;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Supplies one live or ended version to a sorted tree build.
/// </summary>
/// <param name="Key">The encoded key.</param>
/// <param name="EntryReference">The reference stored in the leaf.</param>
/// <param name="Version">The writer and step of the entry.</param>
/// <param name="Deleter">The transaction that ended it, or zero for a live entry.</param>
/// <param name="Payload">The optional bytes stored alongside the entry.</param>
public readonly record struct BTreeBuildEntry(IndexKey Key, ulong EntryReference,
    BTreeEntryVersion Version, TransactionSequence Deleter = default,
    ReadOnlyMemory<byte> Payload = default);
