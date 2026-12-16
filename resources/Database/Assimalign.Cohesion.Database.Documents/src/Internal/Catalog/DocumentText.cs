using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentText(PostingTerm[] Terms, int Length);
