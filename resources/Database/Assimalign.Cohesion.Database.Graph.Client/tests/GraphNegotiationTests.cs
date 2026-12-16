using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Protocol;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphNegotiationTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Graph.Client] - Graph exchanges report failures and warnings with an empty capability list")]
    public async Task Handshake_EmptyCapabilityList_ShouldReceiveFailuresAndSuccessWarnings()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var transport = await harness.ConnectionFactory.ConnectAsync(harness.Listener.EndPoint, harness.Token);
        await using var channel = new ProtocolChannel(transport.AsStream(), GraphProtocol.Family, true);
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, "graph", "tester");
        // Act
        await SendAsync(ProtocolMessageType.Startup, startup.Encode());
        (await ReadAsync()).Type.ShouldBe(ProtocolMessageType.Authenticate);
        await SendAsync(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty);
        var ready = await ReadAsync();
        ready.Type.ShouldBe(ProtocolMessageType.Ready);
        var agreement = ProtocolReadyMessage.Decode(ready.Payload.Span);
        channel.SetAgreement(agreement);
        // Assert
        agreement.Version.ShouldBe(ProtocolVersion.Current);
        agreement.Capabilities.ShouldBeEmpty();
        await ExecuteAsync("MATCH (a)->(b) CALL foo() RETURN a HAVING TRUE");
        var diagnostic = await ReadAsync();
        diagnostic.Type.ShouldBe(ProtocolMessageType.Diagnostics);
        ProtocolDiagnosticsMessage.Decode(diagnostic.Payload.Span).Entries.Count.ShouldBe(2);
        var error = await ReadAsync();
        error.Type.ShouldBe(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(error.Payload.Span).Code.ShouldBe(ProtocolErrorCode.ParseFailure);
        await ExpectIdleAsync();
        await ExecuteAsync("MATCH (n:Absent) RETURN n.name");
        (await ReadAsync()).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultHeader);
        var warning = await ReadAsync();
        warning.Type.ShouldBe(ProtocolMessageType.Diagnostics);
        var entries = ProtocolDiagnosticsMessage.Decode(warning.Payload.Span).Entries;
        entries.Count.ShouldBe(2);
        entries.ShouldContain(item => item.Code == "CG01010");
        entries.ShouldContain(item => item.Code == "CG01023");
        entries.ShouldAllBe(item => item.Severity == ProtocolDiagnosticSeverity.Warning);
        (await ReadAsync()).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);
        await ExpectIdleAsync();
        await SendAsync(ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty);
        (await ReadAsync()).Type.ShouldBe(ProtocolMessageType.Pong);

        async Task ExpectIdleAsync()
        {
            var status = await ReadAsync();
            status.Type.ShouldBe(ProtocolMessageType.Ready);
            ProtocolTransactionStatusMessage.Decode(status.Payload.Span).Status.ShouldBe(ProtocolTransactionStatus.Idle);
        }

        async Task SendAsync(ProtocolMessageType type, ReadOnlyMemory<byte> payload)
        {
            await channel.Writer.WriteFrameAsync(new(type, payload), harness.Token);
            await channel.Writer.FlushAsync(harness.Token);
        }
        async Task<ProtocolFrame> ReadAsync() => (await channel.Reader.ReadFrameAsync(harness.Token)).ShouldNotBeNull();
        Task ExecuteAsync(string statement) => SendAsync((ProtocolMessageType)GraphProtocolMessageType.Execute,
            new GraphProtocolExecuteMessage(statement, new Dictionary<string, byte[]>()).Encode());
    }
}
