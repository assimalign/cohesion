using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol;

/// <summary>The immutable KeyValuePair endpoint message family.</summary>
public static class KeyValueProtocol
{
    /// <summary>Gets the family bound to every KeyValuePair protocol connection.</summary>
    public static ProtocolMessageFamily Family { get; } = new("KeyValuePair",
        [
            new ProtocolCapability("keyvaluepair.function-list", (byte)KeyValueProtocolMessageType.ListFunctions),
            new ProtocolCapability("keyvaluepair.statistics", (byte)KeyValueProtocolMessageType.Statistics),
        ], null,
        5, 6, 7, 8, 9, (byte)KeyValueProtocolMessageType.ListFunctions, (byte)KeyValueProtocolMessageType.Statistics);
}
