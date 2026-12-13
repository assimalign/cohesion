namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Asks the shell to pick a local file and return the path to the host.
/// </summary>
/// <param name="Direction">Either upload or download.</param>
/// <param name="SuggestedFileName">Initial file name for the picker.</param>
/// <param name="CommandId">Command that receives the selected path.</param>
public sealed record FileTransferView(
    FileTransferDirection Direction,
    string SuggestedFileName,
    ToolActionId CommandId) : ToolView;
