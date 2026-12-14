using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Asks the shell to pick local files for upload or a local destination for download.
/// </summary>
/// <param name="Direction">Either upload or download.</param>
/// <param name="SuggestedFileName">Initial file name for the picker.</param>
/// <param name="CommandId">Command that receives the selected path or paths.</param>
/// <param name="Multiple">Whether an upload collects multiple paths in the <c>paths</c> argument.</param>
public sealed record FileTransferView(
    FileTransferDirection Direction,
    string SuggestedFileName,
    ToolActionId CommandId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Multiple = false) : ToolView;
