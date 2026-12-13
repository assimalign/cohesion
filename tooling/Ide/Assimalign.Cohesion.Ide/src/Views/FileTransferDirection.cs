using System.Text.Json.Serialization;

using Assimalign.Cohesion.Ide.Internal;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Determines which end of a transfer the shell's file picker selects.
/// </summary>
[JsonConverter(typeof(ViewEnumConverter<FileTransferDirection>))]
public enum FileTransferDirection
{
    /// <summary>
    /// Choose a local source file to send.
    /// </summary>
    Upload,

    /// <summary>
    /// Choose a local destination for received data.
    /// </summary>
    Download
}
