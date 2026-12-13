using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Extends a resource tool with execution of bound query documents.
/// </summary>
public interface IQueryTool : ITool
{
    /// <summary>
    /// Gets the languages this tool handles.
    /// </summary>
    IReadOnlyList<QueryLanguage> Languages { get; }

    /// <summary>
    /// Runs the requested document or selection against its bound target.
    /// </summary>
    /// <param name="request">The document, optional selection and execution options.</param>
    /// <param name="cancellationToken">Cancels execution.</param>
    /// <returns>A panel containing statement results and diagnostics.</returns>
    /// <exception cref="ToolException">The request or its target is invalid.</exception>
    /// <exception cref="OperationCanceledException">Execution was cancelled.</exception>
    ValueTask<ToolPanel> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken = default);
}
