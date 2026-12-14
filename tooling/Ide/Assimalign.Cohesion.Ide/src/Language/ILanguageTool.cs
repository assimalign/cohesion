using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Provides editing support for a query tool's languages using full document snapshots.
/// All offsets and half-open ranges count UTF-16 code units from the start of the document.
/// </summary>
public interface ILanguageTool : IQueryTool
{
    /// <summary>
    /// Classifies a complete snapshot using local language and cached symbol information.
    /// </summary>
    /// <param name="document">The snapshot being colored, with an optional bound target.</param>
    /// <param name="cancellationToken">Cancels classification.</param>
    /// <returns>Ordered, non-overlapping spans of positive length. The default returns no spans.</returns>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    ValueTask<IReadOnlyList<LanguageToken>> ClassifyAsync(LanguageDocument document,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<LanguageToken>>([]);

    /// <summary>Checks the syntax of every statement without executing the document.</summary>
    /// <param name="document">The snapshot to check.</param>
    /// <param name="cancellationToken">Cancels analysis.</param>
    /// <returns>All current syntax diagnostics, or an empty list to clear them.</returns>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    ValueTask<IReadOnlyList<LanguageDiagnostic>> AnalyzeAsync(LanguageDocument document,
        CancellationToken cancellationToken = default);

    /// <summary>Suggests completions at the insertion point.</summary>
    /// <param name="document">The snapshot being edited.</param>
    /// <param name="offset">Zero-based caret offset, including the end of the document.</param>
    /// <param name="cancellationToken">Cancels completion and any catalog reads.</param>
    /// <returns>Available candidates and whether another request could supply more.</returns>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    ValueTask<LanguageCompletionList> CompleteAsync(LanguageDocument document, int offset,
        CancellationToken cancellationToken = default);

    /// <summary>Describes the symbol under the pointer.</summary>
    /// <param name="document">The snapshot being inspected.</param>
    /// <param name="offset">Zero-based pointer offset.</param>
    /// <param name="cancellationToken">Cancels lookup and any catalog reads.</param>
    /// <returns>The symbol description and range, or null when unknown.</returns>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    ValueTask<LanguageHover?> HoverAsync(LanguageDocument document, int offset,
        CancellationToken cancellationToken = default);
}
