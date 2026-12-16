using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Protocol;

/// <summary>The document endpoint's immutable protocol family.</summary>
public static class DocumentProtocol
{
    /// <summary>
    /// Gets the message family for this endpoint.
    /// </summary>
    public static ProtocolMessageFamily Family { get; } = new("Documents",
        (byte)DocumentProtocolMessageType.Execute,
        (byte)DocumentProtocolMessageType.Document,
        (byte)DocumentProtocolMessageType.Complete,
        (byte)DocumentProtocolMessageType.ResultHeader,
        (byte)DocumentProtocolMessageType.Command,
        (byte)DocumentProtocolMessageType.StoredDocument,
        (byte)DocumentProtocolMessageType.Collection,
        (byte)DocumentProtocolMessageType.Failure);
}
