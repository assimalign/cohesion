using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>Groups completion candidates for a single insertion point.</summary>
/// <param name="Items">Available candidates.</param>
/// <param name="IsIncomplete">Whether to request fresh candidates as typing continues.</param>
public sealed record LanguageCompletionList(IReadOnlyList<LanguageCompletion> Items, bool IsIncomplete = false);
