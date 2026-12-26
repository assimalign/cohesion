using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

public sealed class KeyValueRequestMemoryTests
{
    private const ProtocolMessageType execute = (ProtocolMessageType)KeyValueProtocolMessageType.Execute;
    private const ProtocolMessageType complete = (ProtocolMessageType)KeyValueProtocolMessageType.ResultComplete;

    private readonly ITestOutputHelper _output;

    public KeyValueRequestMemoryTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Request memory: values over the limit give a coded refusal and leave the connection usable (#2317)")]
    [InlineData("empty cells")]
    [InlineData("many names")]
    public async Task ExecuteAsync_ValuesOverTheLimit_ShouldRefuseAndContinue(string shape)
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, 256 * 1024 * 1024, ExecuteAsync_ValuesOverTheLimit_ShouldRefuseAndContinue, shape);
            return;
        }
        byte[] value = DatabaseValueCodec.EncodeComponent(shape == "empty cells" ? new DateTimeOffset?[65_535] : true);
        byte[] payload = TestWire.ParametersPayload("KEYSPACES", TestWire.ParametersPerFrame(value.Length), value);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var refusal = await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Error, token);
            await TestWire.SendAsync(channel, execute, ProtocolExecuteMessage.Create("KEYSPACES").Encode(), token);
            await TestWire.ReadThroughAsync(channel, complete, token);

            // Assert
            refusal.Select(frame => frame.Type).ShouldBe([ProtocolMessageType.Diagnostics, ProtocolMessageType.Error]);
            var diagnostic = ProtocolDiagnosticsMessage.Decode(refusal[0].Payload.Span).Entries.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe("CV05005");
            diagnostic.Message.ShouldNotBeNull().ShouldContain("67108864");
            ProtocolErrorMessage.Decode(refusal[1].Payload.Span).Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Request memory: the values that just fit the limit still work (#2317)")]
    [InlineData(390_167, true)]
    [InlineData(390_168, false)]
    public async Task ExecuteAsync_ValuesAtTheLimit_ShouldDecode(int parameters, bool fits)
    {
        // Arrange
        byte[] payload = TestWire.ParametersPayload("KEYSPACES", parameters, DatabaseValueCodec.EncodeComponent(true));
        (DatabaseRequestMemory.Measure(payload, DatabaseRequestMemory.Component) <= 64L * 1024 * 1024).ShouldBe(fits);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var answer = await TestWire.ReadThroughAsync(channel, fits ? complete : ProtocolMessageType.Error, token);

            // Assert
            answer.Any(frame => frame.Type == (ProtocolMessageType)KeyValueProtocolMessageType.ResultRow).ShouldBe(fits);
        });
    }
}
