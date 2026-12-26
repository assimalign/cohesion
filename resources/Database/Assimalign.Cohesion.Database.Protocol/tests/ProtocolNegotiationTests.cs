using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Protocol.Tests;

public sealed class ProtocolNegotiationTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - Handshake requires a version and capability count in both directions")]
    public void Decode_IncompleteHandshake_ShouldReject()
    {
        // Version 4.0, empty database and principal, no capability count.
        byte[] startup = [0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Should.Throw<ProtocolException>(() => ProtocolStartupMessage.Decode(startup));
        Should.Throw<ProtocolException>(() => new ProtocolStartupMessage(new ProtocolVersion(2, 1), "db", "user").Encode());
        Should.Throw<ProtocolException>(() => ProtocolStartupMessage.Decode([0, 2, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Should.Throw<ProtocolException>(() => ProtocolReadyMessage.Decode([]));
        Should.Throw<ProtocolException>(() => ProtocolReadyMessage.Decode([0, 4, 0, 0]));
        Should.Throw<ProtocolException>(() => ProtocolReadyMessage.Decode([0, 2, 0, 1, 0, 0]));
        new ProtocolReadyMessage(ProtocolVersion.Current, []).Encode().ShouldBe(new byte[] { 0, 4, 0, 0, 0, 0 });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - Channel rejects identifiers outside the model range")]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task ReadFrameAsync_InvalidModelIdentifier_ShouldReject(byte identifier)
    {
        using var stream = new MemoryStream([0, 0, 0, 0, identifier]);
        await using var channel = new ProtocolChannel(stream, new ProtocolMessageFamily("test", 64));
        await Should.ThrowAsync<ProtocolException>(async () => await channel.Reader.ReadFrameAsync(CancellationToken.None));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - capability intersection gates a second endpoint frame")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Negotiate_SecondCapability_ShouldRequireBothPeers(bool advertised)
    {
        // Arrange
        var extra = new ProtocolCapability("test.extra", 64);
        var family = new ProtocolMessageFamily("test", [extra], null, 64);
        using var stream = new MemoryStream();
        await using var channel = new ProtocolChannel(stream, family, true);
        // Act
        var ready = channel.Negotiate(ProtocolVersion.Current, advertised ? ["test.extra", "unknown"] : []);
        // Assert
        ready.Capabilities.Contains("test.extra").ShouldBe(advertised);
        if (advertised)
        {
            await channel.Writer.WriteFrameAsync(new((ProtocolMessageType)64, ReadOnlyMemory<byte>.Empty), CancellationToken.None);
            stream.Position = 0;
            (await channel.Reader.ReadFrameAsync(CancellationToken.None))!.Value.Type.ShouldBe((ProtocolMessageType)64);
        }
        else
        {
            await Should.ThrowAsync<ProtocolException>(async () => await channel.Writer.WriteFrameAsync(new((ProtocolMessageType)64, ReadOnlyMemory<byte>.Empty), CancellationToken.None));
            stream.Length.ShouldBe(0);
            await using var raw = ProtocolFrameWriter.Create(stream, true);
            await raw.WriteFrameAsync(new((ProtocolMessageType)64, ReadOnlyMemory<byte>.Empty), CancellationToken.None);
            stream.Position = 0;
            await Should.ThrowAsync<ProtocolException>(async () => await channel.Reader.ReadFrameAsync(CancellationToken.None));
        }
        Should.Throw<ProtocolException>(() => channel.SetAgreement(ready));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - Diagnostics travels in both directions with an empty agreement")]
    public async Task Channel_Diagnostics_ShouldRoundTrip()
    {
        using var stream = new MemoryStream();
        await using var channel = new ProtocolChannel(stream, new ProtocolMessageFamily("test", 64), true);
        channel.Negotiate(ProtocolVersion.Current, []).Capabilities.ShouldBeEmpty();
        var payload = new ProtocolDiagnosticsMessage([]).Encode();
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Diagnostics, payload), CancellationToken.None);
        stream.Position = 0;
        var frame = (await channel.Reader.ReadFrameAsync(CancellationToken.None)).ShouldNotBeNull();
        frame.Type.ShouldBe(ProtocolMessageType.Diagnostics);
        frame.Payload.ToArray().ShouldBe(payload);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - Startup encodes the capability list after the principal")]
    public void Encode_StartupCapabilities_ShouldRoundTrip()
    {
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, "db", "user") { Capabilities = ["test.one", "test.extra"] };
        // Act
        byte[] payload = startup.Encode();
        int position = 0;
        // Assert
        ProtocolPayload.ReadUInt16(payload, ref position).ShouldBe((ushort)4);
        ProtocolPayload.ReadUInt16(payload, ref position).ShouldBe((ushort)0);
        ProtocolPayload.ReadString(payload, ref position).ShouldBe("db");
        ProtocolPayload.ReadString(payload, ref position).ShouldBe("user");
        position.ShouldBeLessThan(payload.Length);
        ProtocolStartupMessage.Decode(payload).Capabilities.ShouldBe(startup.Capabilities);
        Should.Throw<ProtocolException>(() => ProtocolStartupMessage.Decode(payload.AsSpan(0, position)));
        ProtocolReadyMessage.Decode(new ProtocolReadyMessage(ProtocolVersion.Current, startup.Capabilities).Encode()).Capabilities.ShouldBe(startup.Capabilities);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - malformed capability lists and Ready payloads fail")]
    public void Decode_InvalidCapabilities_ShouldReject()
    {
        // Arrange / Act / Assert
        Should.Throw<ProtocolException>(() => ProtocolReadyMessage.Decode(new byte[] {0}));
        Should.Throw<ProtocolException>(() => ProtocolReadyMessage.Decode(new byte[] {0,4,0,0,0,65}));
        Should.Throw<ProtocolException>(() => new ProtocolReadyMessage(ProtocolVersion.Current, ["test.extra", "test.extra"]).Encode());
        Should.Throw<ProtocolException>(() => new ProtocolReadyMessage(ProtocolVersion.Current, ["Bad Name"]).Encode());
        Should.Throw<ProtocolException>(() => new ProtocolReadyMessage(ProtocolVersion.Current, [new string('a',129)]).Encode());
        Should.Throw<ProtocolException>(() => ProtocolReadyMessage.Decode(new ProtocolReadyMessage(ProtocolVersion.Current, []).Encode().Concat(new byte[]{0}).ToArray()));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - null collections fail at construction and init")]
    public void Construct_NullCollections_ShouldRejectEveryAssignmentPath()
    {
        // Arrange
        var ready = new ProtocolReadyMessage(ProtocolVersion.Current, []);
        var diagnostics = new ProtocolDiagnosticsMessage([]);
        // Act / Assert
        Should.Throw<ArgumentNullException>(() => new ProtocolReadyMessage(ProtocolVersion.Current, null!));
        Should.Throw<ArgumentNullException>(() => new ProtocolDiagnosticsMessage(null!));
        Should.Throw<ArgumentNullException>(() => new ProtocolReadyMessage(ProtocolVersion.Current, []) { Capabilities = null! });
        Should.Throw<ArgumentNullException>(() => new ProtocolDiagnosticsMessage([]) { Entries = null! });
        Should.Throw<ArgumentNullException>(() => ready with { Capabilities = null! });
        Should.Throw<ArgumentNullException>(() => diagnostics with { Entries = null! });
        ready.Capabilities.ShouldBeEmpty();
        diagnostics.Entries.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - absent diagnostic strings round trip as null")]
    [InlineData(null, null)]
    [InlineData("", "")]
    public void Decode_EmptyDiagnosticStrings_ShouldNormalizeToNull(string? code, string? message)
    {
        // Arrange
        var diagnostic = new ProtocolDiagnostic(ProtocolDiagnosticSeverity.Warning, code, message, null, null, 1);
        // Act
        var decoded = ProtocolDiagnosticsMessage.Decode(new ProtocolDiagnosticsMessage([diagnostic]).Encode()).Entries.ShouldHaveSingleItem();
        // Assert
        decoded.Code.ShouldBeNull();
        decoded.Message.ShouldBeNull();
        decoded.ShouldBe(diagnostic with { Code = null, Message = null });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - hostile Ready names are rejected before string allocation")]
    public void Decode_HostileReadyName_ShouldAllocateOnlyBoundedRejection()
    {
        // Arrange: one 16,000-byte ASCII name fits the Ready payload limit.
        var buffer = new List<byte>();
        ProtocolPayload.WriteUInt16(buffer, 3);
        ProtocolPayload.WriteUInt16(buffer, 0);
        ProtocolPayload.WriteUInt16(buffer, 1);
        ProtocolPayload.WriteString(buffer, new string('a', 16000));
        byte[] payload = buffer.ToArray();
        for (int index = 0; index < 20; index++) { RejectHostileReady(payload); }
        // Act: keep assertion-framework allocations outside the measured synchronous call.
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool rejected = RejectHostileReady(payload);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Assert: an allocated UTF-16 name alone would exceed 32,000 bytes.
        rejected.ShouldBeTrue();
        allocated.ShouldBeLessThan(4096);
    }

    private static bool RejectHostileReady(byte[] payload)
    {
        try { ProtocolReadyMessage.Decode(payload); return false; }
        catch (ProtocolException) { return true; }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - Diagnostics preserves every field and enforces bounds")]
    public void Decode_DiagnosticPayload_ShouldRoundTripAndRejectMalformed()
    {
        // Arrange
        ProtocolDiagnostic[] entries = [new(ProtocolDiagnosticSeverity.Warning,"W1","warning π",0,4,2), new(ProtocolDiagnosticSeverity.Error,"E1","failure",null,null,1)];
        byte[] payload = new ProtocolDiagnosticsMessage(entries).Encode();
        // Act / Assert
        ProtocolDiagnosticsMessage.Decode(payload).Entries.ShouldBe(entries);
        for (int length = 0; length < payload.Length; length++)
        {
            int truncated = length;
            Should.Throw<ProtocolException>(() => ProtocolDiagnosticsMessage.Decode(payload.AsSpan(0,truncated)));
        }
        Should.Throw<ProtocolException>(() => ProtocolDiagnosticsMessage.Decode(payload.Concat(new byte[]{0}).ToArray()));
        payload[4] = 255;
        Should.Throw<ProtocolException>(() => ProtocolDiagnosticsMessage.Decode(payload));
        Should.Throw<ProtocolException>(() => new ProtocolDiagnosticsMessage(Enumerable.Repeat(entries[0],ProtocolDiagnosticsMessage.MaxEntryCount+1).ToArray()).Encode());
        Should.Throw<ProtocolException>(() => new ProtocolDiagnosticsMessage([entries[0] with { Message = new string('x',ProtocolDiagnosticsMessage.MaxPayloadLength) }]).Encode());
        Should.Throw<ProtocolException>(() => ProtocolDiagnosticsMessage.Decode(new byte[ProtocolDiagnosticsMessage.MaxPayloadLength+1]));
        Should.Throw<ProtocolException>(() => new ProtocolDiagnosticsMessage([entries[0] with { End = -1 }]).Encode());
        Should.Throw<ProtocolException>(() => new ProtocolDiagnosticsMessage([entries[0] with { Line = 0 }]).Encode());
    }
}
