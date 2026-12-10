using System;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// One distinct, byte-ordered term of a document and its caller-encoded posting data.
/// </summary>
/// <param name="Term">The complete term in dictionary order.</param>
/// <param name="Payload">The positions, weights or other document-local data for this term.</param>
public readonly record struct PostingTerm(IndexKey Term, ReadOnlyMemory<byte> Payload);
