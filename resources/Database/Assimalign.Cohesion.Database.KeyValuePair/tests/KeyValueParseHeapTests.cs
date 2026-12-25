using System;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Tests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

public sealed class KeyValueParseHeapTests
{
    private readonly ITestOutputHelper _output;

    public KeyValueParseHeapTests(ITestOutputHelper output) => _output = output;

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - A full frame gives a coded refusal and leaves the connection usable")]
    [InlineData("CALL f ", "@a ", "", 16, "CV05005")]
    [InlineData("WRITE ", "DELETE @a ", "", 16, "CV05005")]
    [InlineData("", "a", "", 16, "CV05005")]
    [InlineData("", "a", "", 15, "CV00003")]
    [InlineData("GET @", "a", "", 16, "CV05005")]
    [InlineData("GET @", "a", "", 15, "CV01017")]
    public async Task ExecuteAsync_WideStatement_ShouldRefuseAndContinue(string prefix, string unit, string suffix,
        int mebibytes, string code)
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, 256 * 1024 * 1024, ExecuteAsync_WideStatement_ShouldRefuseAndContinue,
                prefix, unit, suffix, mebibytes, code);
            return;
        }
        var payload = TestWire.ExecutePayload(prefix, unit, suffix, mebibytes * 1024 * 1024);
        var local = Should.Throw<DatabaseParseException>(() =>
            KeyValueCommandParser.Parse(Encoding.UTF8.GetString(payload, 4, payload.Length - 8), null));
        local.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            const ProtocolMessageType execute = (ProtocolMessageType)KeyValueProtocolMessageType.Execute;

            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var diagnostics = ProtocolDiagnosticsMessage.Decode((await TestWire.ReadAsync(channel,
                ProtocolMessageType.Diagnostics, token)).Payload.Span).Entries;
            var failure = ProtocolErrorMessage.Decode((await TestWire.ReadAsync(channel,
                ProtocolMessageType.Error, token)).Payload.Span);
            await TestWire.SendAsync(channel, execute,
                ProtocolExecuteMessage.Create("KEYSPACES").Encode(), token);

            // Assert
            failure.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
            failure.Message.Length.ShouldBeLessThan(1000);
            diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
            await TestWire.ReadAsync(channel, (ProtocolMessageType)KeyValueProtocolMessageType.ResultHeader, token);
            await TestWire.ReadAsync(channel, (ProtocolMessageType)KeyValueProtocolMessageType.ResultRow, token);
            await TestWire.ReadAsync(channel, (ProtocolMessageType)KeyValueProtocolMessageType.ResultComplete, token);
        });
    }
}
