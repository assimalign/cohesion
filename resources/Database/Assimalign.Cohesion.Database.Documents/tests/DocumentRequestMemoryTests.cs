using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Tests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentRequestMemoryTests
{
    private const ProtocolMessageType execute = (ProtocolMessageType)DocumentProtocolMessageType.Execute;
    private const ProtocolMessageType command = (ProtocolMessageType)DocumentProtocolMessageType.Command;
    private const long limit = 64L * 1024 * 1024;

    private readonly ITestOutputHelper _output;

    public DocumentRequestMemoryTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents] - Request memory: JSON over the budget gives a coded refusal, fails the transaction and leaves the connection usable (#2317)")]
    [InlineData("parameter")]
    [InlineData("parameters")]
    [InlineData("document")]
    [InlineData("document names")]
    public async Task ExecuteAsync_JsonOverTheBudget_ShouldRefuseAndContinue(string shape)
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, 256 * 1024 * 1024, ExecuteAsync_JsonOverTheBudget_ShouldRefuseAndContinue, shape);
            return;
        }
        const int size = 16 * 1024 * 1024 - 1024;
        byte[] payload = shape switch
        {
            "parameter" => Execute("SELECT * FROM c", Array("{\"p\":[", (size - 8) / 2, "]}")),
            "parameters" => Execute("SELECT * FROM c", Members(size)),
            "document names" => Put(Members(size)),
            _ => Put(Array("[", (size - 2) / 2, "]")),
        };
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            await AnswerAsync(channel, execute, Execute("CREATE COLLECTION c", "{}"u8), token);
            await AnswerAsync(channel, execute, Execute("BEGIN", "{}"u8), token);

            // Act
            var refusal = await AnswerAsync(channel, shape.StartsWith("document") ? command : execute, payload, token);
            await AnswerAsync(channel, execute, Execute("ROLLBACK", "{}"u8), token);
            var next = await AnswerAsync(channel, command, Put("[1]"u8), token);

            // Assert
            refusal.Length.ShouldBe(2);
            var failure = DocumentProtocolFailureMessage.Decode(refusal[0].Payload.Span);
            failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            failure.Message.ShouldContain("67108864");
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
            ProtocolTransactionStatusMessage.Decode(refusal[1].Payload.Span).Status.ShouldBe(ProtocolTransactionStatus.Failed);
            next.ShouldContain(frame => frame.Type == (ProtocolMessageType)DocumentProtocolMessageType.StoredDocument);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents] - Request memory: the largest JSON that fits the budget still works (#2317)")]
    [InlineData("parameter", 4_793_471, true)]
    [InlineData("parameter", 4_793_472, false)]
    [InlineData("document", 4_793_479, true)]
    [InlineData("document", 4_793_480, false)]
    public async Task ExecuteAsync_JsonAtTheBudget_ShouldBeAccepted(string shape, int items, bool fits)
    {
        // Arrange
        byte[] json = shape == "parameter" ? Array("{\"p\":[", items, "]}") : Array("[", items, "]");
        ((shape == "parameter" ? DocumentRequestMemory.Parameters(json) : DocumentRequestMemory.Content(json)) <= limit).ShouldBe(fits);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            await AnswerAsync(channel, execute, Execute("CREATE COLLECTION c", "{}"u8), token);

            // Act
            var answer = shape == "parameter"
                ? await AnswerAsync(channel, execute, Execute("SELECT * FROM c", json), token)
                : await AnswerAsync(channel, command, Put(json), token);

            // Assert
            answer.Any(frame => frame.Type == (ProtocolMessageType)DocumentProtocolMessageType.Complete).ShouldBe(fits);
            answer.Any(frame => frame.Type == (ProtocolMessageType)DocumentProtocolMessageType.Failure).ShouldBe(!fits);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents] - Request memory: the estimate counts the text, the tokens and the names (#2317)")]
    [InlineData("1", 128 + 1 + 12, 1 + 12)]
    [InlineData("{}", 128 + 2 + 2 * 12, 2 + 2 * 12)]
    [InlineData("{\"p\":1}", 128 + 7 + 4 * 12 + 66, 7 + 4 * 12 + 192 + 2)]
    [InlineData("{\"p\":{\"q\":[1,2]},\"long\":\"x\"}", 128 + 28 + 12 * 12 + 66 + 72, 28 + 12 * 12 + 2 * 192 + 2 + 8)]
    // The names of an object are released at its end, so equal objects in a row count once.
    [InlineData("{\"p\":[{\"q\":1},{\"q\":1}],\"long\":2}", 128 + 32 + 15 * 12 + 66 + 72, 32 + 15 * 12 + 2 * 192 + 2 + 8)]
    [InlineData("{\"p\":{\"q\":1,\"r\":2}}", 128 + 19 + 9 * 12 + 3 * 66, 19 + 9 * 12 + 192 + 2)]
    public void Measure_Json_ShouldCountTextTokensAndNames(string json, long content, long parameters)
    {
        // Arrange
        byte[] text = Encoding.UTF8.GetBytes(json);

        // Act and assert
        DocumentRequestMemory.Content(text).ShouldBe(content);
        DocumentRequestMemory.Parameters(text).ShouldBe(parameters);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents] - Request memory: the deepest JSON of a request is measured whole (#2317)")]
    public void Measure_DeepestJson_ShouldCountEveryLevel()
    {
        // Arrange: a request may nest 256 levels.
        const int levels = 256;
        byte[] text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"p\":", levels)) + "1" + new string('}', levels));
        int json = text.Length + 12 * (3 * levels + 1);

        // Act and assert
        DocumentRequestMemory.Content(text).ShouldBe(128 + json + 66 * levels);
        DocumentRequestMemory.Parameters(text).ShouldBe(json + 192 + 2);
    }

    private static async Task<ProtocolFrame[]> AnswerAsync(ProtocolChannel channel, ProtocolMessageType type, byte[] payload, CancellationToken token)
    {
        await TestWire.SendAsync(channel, type, payload, token);
        return [.. await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token)];
    }

    private static byte[] Execute(string statement, ReadOnlySpan<byte> parameters)
        => new DocumentProtocolExecuteMessage(statement, parameters.ToArray()).Encode();

    private static byte[] Put(ReadOnlySpan<byte> content)
        => new DocumentProtocolCommandMessage(DocumentProtocolOperation.Put, "c", "k", null, content.ToArray()).Encode();

    private static byte[] Array(string start, int items, string end)
    {
        byte[] json = new byte[start.Length + 2 * items - 1 + end.Length];
        json.AsSpan().Fill((byte)',');
        Encoding.ASCII.GetBytes(start, json);
        for (int i = 0; i < items; i++) { json[start.Length + 2 * i] = (byte)'0'; }
        Encoding.ASCII.GetBytes(end, json.AsSpan(json.Length - end.Length));
        return json;
    }

    private static byte[] Members(int size)
    {
        var json = new StringBuilder(size).Append('{');
        for (int i = 0; json.Length < size - 20; i++) { json.Append(i == 0 ? "\"" : ",\"").Append(i).Append("\":1"); }
        return Encoding.ASCII.GetBytes(json.Append('}').ToString());
    }
}
