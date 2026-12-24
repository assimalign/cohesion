using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

// Shared source uses the Database test namespace so each model supplies its own session writer.
namespace Assimalign.Cohesion.Database.Tests;

public sealed class DatabaseWireFailureTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - A failure longer than a frame leaves the session usable")]
    public async Task WriteErrorAsync_OversizedReason_ShouldKeepCompleteScalarsAndAnswerPing()
    {
        // Arrange
        string prefix = new('x', 4095);
        string message = prefix + "\U00010428" + new string('y', (int)ProtocolFrameHeader.MaxPayloadLength);

        // Act
        await TestWire.RunAsync(async (channel, session, token) =>
        {
            await TestWire.WriteErrorAsync(session, message, token);
            var error = ProtocolErrorMessage.Decode((await TestWire.ReadAsync(channel, ProtocolMessageType.Error, token)).Payload.Span);
            await TestWire.SendAsync(channel, ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty, token);

            // Assert
            error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            error.Message.ShouldBe(prefix + " [truncated]");
            await TestWire.ReadAsync(channel, ProtocolMessageType.Pong, token);
        });
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Each diagnostic fits before the aggregate payload check")]
    public void PrepareDiagnostics_LargeEntries_ShouldKeepEachReason()
    {
        // Arrange
        string message = new('x', ProtocolDiagnosticsMessage.MaxPayloadLength);
        var entry = new Diagnostic { Code = "TEST", Message = message, Severity = DiagnosticSeverity.Error };

        // Act
        byte[] prepared = DatabaseWire.PrepareDiagnostics([entry, entry]).ShouldNotBeNull();
        byte[] single = DatabaseWire.ErrorDiagnostic("TEST", message);

        // Assert
        string expected = message[..4096] + " [truncated]";
        var entries = ProtocolDiagnosticsMessage.Decode(prepared).Entries;
        entries.Count.ShouldBe(2);
        foreach (var item in entries) { item.Message.ShouldBe(expected); }
        ProtocolDiagnosticsMessage.Decode(single).Entries.ShouldHaveSingleItem().Message.ShouldBe(expected);
    }
}
