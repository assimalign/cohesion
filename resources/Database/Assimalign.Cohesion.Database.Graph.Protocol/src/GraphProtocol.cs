using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Protocol;

/// <summary>The graph endpoint's immutable protocol family.</summary>
public static class GraphProtocol
{
    /// <summary>
    /// Gets the message family for this endpoint.
    /// </summary>
    public static ProtocolMessageFamily Family { get; } = new("Graph",
        (byte)GraphProtocolMessageType.Execute,
        (byte)GraphProtocolMessageType.ResultHeader,
        (byte)GraphProtocolMessageType.ResultRow,
        (byte)GraphProtocolMessageType.ResultComplete,
        (byte)GraphProtocolMessageType.ExecutePaths,
        (byte)GraphProtocolMessageType.Path,
        (byte)GraphProtocolMessageType.PathsComplete);
}
