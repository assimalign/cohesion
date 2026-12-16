using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Protocol;

/// <summary>Defines the Blob message family and its bounded content payload size.</summary>
public static class BlobProtocol
{
    /// <summary>The largest content chunk, in bytes, in the version 1 Blob family.</summary>
    public const int MaxChunkLength = 64 * 1024;

    /// <summary>
    /// Gets the message family for this endpoint.
    /// </summary>
    public static ProtocolMessageFamily Family { get; } = new("Blob",
        (byte)BlobProtocolMessageType.Read,
        (byte)BlobProtocolMessageType.Write,
        (byte)BlobProtocolMessageType.TransferStart,
        (byte)BlobProtocolMessageType.Chunk,
        (byte)BlobProtocolMessageType.TransferComplete,
        (byte)BlobProtocolMessageType.ChunkAcknowledgement,
        (byte)BlobProtocolMessageType.Delete,
        (byte)BlobProtocolMessageType.GetProperties,
        (byte)BlobProtocolMessageType.List,
        (byte)BlobProtocolMessageType.Properties,
        (byte)BlobProtocolMessageType.OperationComplete,
        (byte)BlobProtocolMessageType.ListContainers,
        (byte)BlobProtocolMessageType.ContainerProperties,
        (byte)BlobProtocolMessageType.GetContainerStatistics,
        (byte)BlobProtocolMessageType.ContainerStatistics);
}
