using System;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Tests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphParseHeapTests
{
    private readonly ITestOutputHelper _output;

    public GraphParseHeapTests(ITestOutputHelper output) => _output = output;

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - A full frame gives a coded refusal and leaves the connection usable")]
    [InlineData("RETURN [1", ",1", "]", 16, "CG05034")]
    [InlineData("RETURN ", "(", "1", 16, "CG05034")]
    [InlineData("", "?", "", 16, "CG05034")]
    [InlineData("", "a", "", 16, "CG05034")]
    [InlineData("", "a", "", 15, "CK00001")]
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
            GraphQueryRequest.FromGql(Encoding.UTF8.GetString(payload, 4, payload.Length - 8)));
        local.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            const ProtocolMessageType execute = (ProtocolMessageType)GraphProtocolMessageType.Execute;

            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var diagnostics = ProtocolDiagnosticsMessage.Decode((await TestWire.ReadAsync(channel,
                ProtocolMessageType.Diagnostics, token)).Payload.Span).Entries;
            var failure = ProtocolErrorMessage.Decode((await TestWire.ReadAsync(channel,
                ProtocolMessageType.Error, token)).Payload.Span);
            await TestWire.ReadAsync(channel, ProtocolMessageType.Ready, token);
            await TestWire.SendAsync(channel, execute,
                GraphProtocolExecuteMessage.Create("RETURN 1").Encode(), token);

            // Assert
            failure.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
            failure.Message.Length.ShouldBeLessThan(1000);
            diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
            await TestWire.ReadAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.ResultHeader, token);
            await TestWire.ReadAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.ResultRow, token);
            await TestWire.ReadAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.ResultComplete, token);
            await TestWire.ReadAsync(channel, ProtocolMessageType.Ready, token);
        });
    }
}
