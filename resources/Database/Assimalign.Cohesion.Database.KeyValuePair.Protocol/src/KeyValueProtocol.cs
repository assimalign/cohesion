using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol;

/// <summary>The immutable KeyValuePair endpoint message family.</summary>
public static class KeyValueProtocol
{
    /// <summary>
    /// Gets the message family for this endpoint.
    /// </summary>
    public static ProtocolMessageFamily Family { get; } = new("KeyValuePair",
        (byte)KeyValueProtocolMessageType.Execute,
        (byte)KeyValueProtocolMessageType.ResultHeader,
        (byte)KeyValueProtocolMessageType.ResultRow,
        (byte)KeyValueProtocolMessageType.ResultComplete,
        (byte)KeyValueProtocolMessageType.ListFunctions,
        (byte)KeyValueProtocolMessageType.Statistics);
}
