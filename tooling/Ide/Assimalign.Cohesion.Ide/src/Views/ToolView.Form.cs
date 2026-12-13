using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Collects arguments for a tool command.
/// </summary>
/// <param name="Id">Form identifier within the panel.</param>
/// <param name="Title">Heading.</param>
/// <param name="Fields">Input controls in display order.</param>
/// <param name="CommandId">Command invoked on submission.</param>
/// <param name="SubmitLabel">Submit button label.</param>
public sealed record FormView(
    string Id,
    string Title,
    IReadOnlyList<FormField> Fields,
    ToolActionId CommandId,
    string SubmitLabel) : ToolView;
