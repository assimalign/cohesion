using System.Text.Json.Serialization;

// File-level namespace exception: AppHosts use this enum through their shared Providers import.
namespace Assimalign.Cohesion.Networking.ResourceModel;

/// <summary>
/// Who may reach an exposed port.
/// </summary>
public enum ExposureVisibility
{
    /// <summary>
    /// Other resources in the same environment.
    /// </summary>
    [JsonStringEnumMemberName("internal")]
    Internal,

    /// <summary>
    /// Clients outside the environment.
    /// </summary>
    [JsonStringEnumMemberName("public")]
    Public,
}
