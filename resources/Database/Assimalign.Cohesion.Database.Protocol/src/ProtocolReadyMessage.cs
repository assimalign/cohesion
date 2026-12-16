using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Protocol.Internal;

namespace Assimalign.Cohesion.Database.Protocol;

/// <summary>The negotiated version and two-sided capability intersection.</summary>
/// <param name="Version">The agreed version.</param>
/// <param name="Capabilities">The agreed capability names, in server registration order.</param>
/// <exception cref="ArgumentNullException">The collection is null, including an init assignment.</exception>
[global::System.Diagnostics.DebuggerDisplay("ProtocolReadyMessage")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Protocol.ProtocolReadyMessage.DebugView))]
public sealed record ProtocolReadyMessage(ProtocolVersion Version, IReadOnlyList<string> Capabilities)
{
    private IReadOnlyList<string> _capabilities = Capabilities ?? throw new ArgumentNullException(nameof(Capabilities));

    /// <summary>Gets or initializes the non-null collection.</summary>
    /// <exception cref="ArgumentNullException">The assigned collection is null.</exception>
    public IReadOnlyList<string> Capabilities
    {
        get => _capabilities;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _capabilities = value;
        }
    }
    /// <summary>Encodes the agreed version and capability list.</summary>
    /// <returns>The payload.</returns>
    /// <exception cref="ProtocolException">The capabilities are malformed or invalid for the version.</exception>
    public byte[] Encode()
    {
        if (Version != ProtocolVersion.Current) { throw new ProtocolException(ErrorMessages.ReadyInvalid); }
        var buffer = new List<byte>();
        ProtocolPayload.WriteUInt16(buffer, Version.Major);
        ProtocolPayload.WriteUInt16(buffer, Version.Minor);
        ProtocolCapabilityCodec.Write(buffer, Capabilities);
        return buffer.ToArray();
    }

    /// <summary>Decodes the agreed version and capability list.</summary>
    /// <param name="payload">The frame payload.</param>
    /// <returns>The agreement.</returns>
    /// <exception cref="ProtocolException">The payload is malformed.</exception>
    public static ProtocolReadyMessage Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ProtocolCapabilityCodec.MaxPayloadLength) { throw new ProtocolException(ErrorMessages.ReadyInvalid); }
        int position = 0;
        var version = new ProtocolVersion(ProtocolPayload.ReadUInt16(payload, ref position), ProtocolPayload.ReadUInt16(payload, ref position));
        if (version != ProtocolVersion.Current) { throw new ProtocolException(ErrorMessages.ReadyInvalid); }
        return new(version, ProtocolCapabilityCodec.Read(payload, ref position));
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Protocol.ProtocolReadyMessage _target;

        public DebugView(global::Assimalign.Cohesion.Database.Protocol.ProtocolReadyMessage value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Protocol.ProtocolVersion Version => _target.Version;
        public global::System.Collections.Generic.IReadOnlyList<string> Capabilities => _target.Capabilities;
    }
}
