using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Advertises the negotiated contract and registered tools.
/// </summary>
/// <param name="ContractVersion">Host contract version.</param>
/// <param name="HostVersion">Host build version.</param>
/// <param name="Tools">Available tools and query languages.</param>
public sealed record InitializeResult(
    int ContractVersion,
    string HostVersion,
    IReadOnlyList<ToolDescriptor> Tools);
