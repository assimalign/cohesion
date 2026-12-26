namespace Assimalign.Cohesion.Database.Documents.Internal;

// The texts that a pattern can match. Without an upper bound they reach to the end of all texts.
internal sealed record DocumentTextRange(DocumentSeekBound Lower, DocumentSeekBound? Upper);
