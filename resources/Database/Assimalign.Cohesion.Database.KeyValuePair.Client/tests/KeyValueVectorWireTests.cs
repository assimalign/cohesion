using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client.Tests;

public sealed class KeyValueVectorWireTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - A vector or spatial parameter receives a coded refusal on the same reusable connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeFunctionAsync_UnsupportedParameter_ShouldKeepConnection(bool tcp)
    {
        await using var harness = await KeyValueClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());
        Guid session = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        foreach (object value in new object[] { DatabaseVector.Create([1f, 2f]),
            DatabaseGeometry.Parse("POINT(1 2)"), DatabaseGeography.Parse("POINT(1 2)") })
        {
            var error = await Should.ThrowAsync<KeyValueClientException>(async () =>
                await connection.InvokeFunctionAsync("f", [value], KeyValueClientTestHarness.Timeout()));

            error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
            error.Message.ShouldNotContain("CV02017:");
            error.ConnectionUsable.ShouldBeTrue();
        }
        (await connection.ExistsAsync(new byte[] { 42 }, KeyValueClientTestHarness.Timeout())).ShouldBeFalse();
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - An array parameter receives a coded refusal on the same reusable connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeFunctionAsync_ArrayParameter_ShouldKeepConnection(bool tcp)
    {
        await using var harness = await KeyValueClientTestHarness.StartAsync(tcp: tcp, configureFunctions: functions =>
            functions.Add(KeyValueFunction.Create<byte[], byte[]>("binary", bytes => bytes)));
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());
        Guid session = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        foreach (Array value in new Array[] { new[] { 1 }, new int?[] { 1, null }, new[] { "s" }, new object?[] { null } })
        {
            var error = await Should.ThrowAsync<KeyValueClientException>(async () =>
                await connection.InvokeFunctionAsync("binary", [value], KeyValueClientTestHarness.Timeout()));
            error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            error.Message.ShouldStartWith("CV02017:");
            error.ConnectionUsable.ShouldBeTrue();
        }
        await Should.ThrowAsync<ArgumentException>(async () =>
            await connection.InvokeFunctionAsync("binary", [new List<int> { 1 }], KeyValueClientTestHarness.Timeout()));
        var binary = await connection.InvokeFunctionAsync("binary", [new sbyte[] { -1 }], KeyValueClientTestHarness.Timeout());
        binary.ShouldBeOfType<byte[]>().ShouldBe(new byte[] { 255 });
        (await connection.ExistsAsync(new byte[] { 42 }, KeyValueClientTestHarness.Timeout())).ShouldBeFalse();
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }
}
