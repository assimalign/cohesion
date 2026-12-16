using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Protocol;

/// <summary>The immutable Sql endpoint message family.</summary>
public static class SqlProtocol
{
    /// <summary>
    /// Gets the message family for this endpoint.
    /// </summary>
    public static ProtocolMessageFamily Family { get; } = new("Sql", [], "DISCARD ALL",
        (byte)SqlProtocolMessageType.Execute,
        (byte)SqlProtocolMessageType.ResultHeader,
        (byte)SqlProtocolMessageType.ResultRow,
        (byte)SqlProtocolMessageType.ResultComplete,
        (byte)SqlProtocolMessageType.CopyTo,
        (byte)SqlProtocolMessageType.CopyStart,
        (byte)SqlProtocolMessageType.CopyData,
        (byte)SqlProtocolMessageType.CopyComplete,
        (byte)SqlProtocolMessageType.CopyAcknowledged);
}
