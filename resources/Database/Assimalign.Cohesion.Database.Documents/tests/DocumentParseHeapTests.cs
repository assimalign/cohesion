using System;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Tests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentParseHeapTests
{
    private readonly ITestOutputHelper _output;

    public DocumentParseHeapTests(ITestOutputHelper output) => _output = output;

    [Theory(DisplayName = "Cohesion Test [Database.Documents] - A full frame gives a coded refusal and leaves the connection usable")]
    [InlineData("SELECT [1", ",1", "]", 16, "CD05025")]
    [InlineData("SELECT ", "(", "1", 16, "CD05025")]
    [InlineData("", "?", "", 16, "CD05025")]
    [InlineData("", "a", "", 16, "CD05025")]
    [InlineData("", "a", "", 15, "CD00002")]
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
        var payload = TestWire.ExecutePayload(prefix, unit, suffix, mebibytes * 1024 * 1024, "{}"u8);
        var local = Should.Throw<DatabaseParseException>(() =>
            DocumentQueryRequest.FromOql(Encoding.UTF8.GetString(payload, 4, payload.Length - 10)));
        local.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            const ProtocolMessageType execute = (ProtocolMessageType)DocumentProtocolMessageType.Execute;

            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var failure = DocumentProtocolFailureMessage.Decode((await TestWire.ReadAsync(channel,
                (ProtocolMessageType)DocumentProtocolMessageType.Failure, token)).Payload.Span);
            var diagnostics = failure.Diagnostics;
            await TestWire.ReadAsync(channel, ProtocolMessageType.Ready, token);
            await TestWire.SendAsync(channel, execute,
                DocumentProtocolExecuteMessage.Create("SELECT * FROM cohesion_schema.collections").Encode(), token);

            // Assert
            failure.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
            failure.Message.Length.ShouldBeLessThan(1000);
            diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
            await TestWire.ReadAsync(channel, (ProtocolMessageType)DocumentProtocolMessageType.ResultHeader, token);
            await TestWire.ReadAsync(channel, (ProtocolMessageType)DocumentProtocolMessageType.Complete, token);
            await TestWire.ReadAsync(channel, ProtocolMessageType.Ready, token);
        });
    }
}
