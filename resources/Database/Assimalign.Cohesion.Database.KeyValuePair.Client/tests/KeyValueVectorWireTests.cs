using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client.Tests;

public sealed class KeyValueVectorWireTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - A vector parameter receives a coded refusal on the same reusable connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeFunctionAsync_VectorParameter_ShouldKeepConnection(bool tcp)
    {
        await using var harness = await KeyValueClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());
        Guid session = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        var error = await Should.ThrowAsync<KeyValueClientException>(async () =>
            await connection.InvokeFunctionAsync("f", [DatabaseVector.Create([1f, 2f])], KeyValueClientTestHarness.Timeout()));

        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Message.ShouldStartWith("CV02017:");
        error.ConnectionUsable.ShouldBeTrue();
        (await connection.ExistsAsync(new byte[] { 42 }, KeyValueClientTestHarness.Timeout())).ShouldBeFalse();
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }
}
