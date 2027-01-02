using System;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Inspects the body of a pinned page while the caller holds its structure stable.
/// </summary>
/// <typeparam name="TState">The caller's search or other read state.</typeparam>
/// <param name="body">The page body, borrowed for this call. The reader must leave it unchanged.</param>
/// <param name="state">The state to update with the result of the read.</param>
public delegate void StoragePageReader<TState>(scoped Span<byte> body, ref TState state)
    where TState : allows ref struct;
