using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Asks the shell to present a modal question and invoke a command if the user chooses an answer.
/// </summary>
/// <param name="Message">Question text.</param>
/// <param name="Field">Argument name that receives the selected value.</param>
/// <param name="Choices">
/// Available answers in display order. A shell may make the first choice the default,
/// so list the safest answer first. The shell adds Cancel.
/// </param>
/// <param name="CommandId">Command invoked with the selected value and original arguments.</param>
public sealed record ChoiceView(
    string Message,
    string Field,
    IReadOnlyList<ToolChoice> Choices,
    ToolActionId CommandId) : ToolView;
