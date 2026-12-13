using System.Collections.Generic;
using System.Text.Json;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Identifies the shell and supplies settings for the new session.
/// </summary>
/// <param name="ContractVersion">Contract version requested by the shell.</param>
/// <param name="ClientName">Name of the IDE client.</param>
/// <param name="ClientVersion">Client version string.</param>
/// <param name="Settings">Settings objects keyed by tool identifier.</param>
public sealed record InitializeRequest(
    int ContractVersion,
    string ClientName,
    string ClientVersion,
    IReadOnlyDictionary<string, JsonElement>? Settings = null);
