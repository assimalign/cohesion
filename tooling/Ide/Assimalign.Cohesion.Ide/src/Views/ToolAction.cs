using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes an action available on a tree node.
/// </summary>
/// <param name="Id">Panel action or command identifier.</param>
/// <param name="Title">Menu label.</param>
/// <param name="Icon">Semantic icon identifier.</param>
/// <param name="IsDefault">Whether double-click invokes this action.</param>
/// <param name="InvokesCommand">True to invoke a command, false to request a panel.</param>
/// <param name="AcceptsFiles">Whether the shell may invoke this action with local paths from a file drop.</param>
public sealed record ToolAction(
    ToolActionId Id,
    string Title,
    string Icon,
    bool IsDefault = false,
    bool InvokesCommand = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AcceptsFiles = false);
