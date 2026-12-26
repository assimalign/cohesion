using System;

using Assimalign.Cohesion.Database.Graph.Protocol.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Protocol;

/// <summary>Encodes Graph composite values, exact Decimal bits and scalar DatabaseValueCodec components.</summary>
/// <remarks>This wire format is independent of index keys.
/// Lists decode to object arrays; maps decode to read-only ordinal string dictionaries.
/// A result can also carry nodes, relationships and paths. A request cannot, so <see cref="Encode"/> refuses them.</remarks>
public static class GraphValueCodec
{
    /// <summary>The maximum nested container depth (a root value has depth zero).</summary>
    public const int MaxDepth = GraphValueEncoding.MaxDepth;
    /// <summary>The maximum total values, including the root, in one encoded value.</summary>
    public const int MaxValueCount = GraphValueEncoding.MaxValueCount;
    /// <summary>The maximum encoded size of one value or row.</summary>
    public const int MaxPayloadLength = GraphValueEncoding.MaxPayloadLength;

    /// <summary>
    /// Encodes one scalar, list or map of a request with explicit runtime type tags.
    /// </summary>
    /// <param name="value">The value to encode.</param>
    /// <returns>The complete encoded value.</returns>
    /// <exception cref="DatabaseTypeException">A type or format bound is unsupported.</exception>
    public static byte[] Encode(object? value) => GraphValueEncoding.Encode<GraphEncodingMessages>(value);

    /// <summary>
    /// Decodes one bounded composite component of a result.
    /// </summary>
    /// <param name="payload">The complete component.</param>
    /// <returns>The decoded value with scalar runtime types preserved.</returns>
    /// <exception cref="ProtocolException">The component is malformed or exceeds a bound.</exception>
    public static object? Decode(ReadOnlySpan<byte> payload)
    {
        var decoded = GraphValueEncoding.Decode<GraphEncodingMessages>(payload, entities: true);
        if (decoded.ContainsVector || decoded.ContainsArray || decoded.ContainsSpatial) { throw new ProtocolException(ErrorMessages.CompositeMalformed); }
        return decoded.Value;
    }

}
