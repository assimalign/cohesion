using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

public sealed class KeyValueArrayRefusalTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands validate CLR arrays when binding an operand")]
    [InlineData("GET @p")]
    [InlineData("CALL missing @p")]
    public async Task ExecuteCommandTextAsync_ArrayParameter_ShouldLeaveSessionUsable(string statement)
    {
        await using var engine = KeyValueDatabaseEngine.Create("arrays", new KeyValueDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("data", TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        var parameters = new Dictionary<string, object?>();
        foreach (Array value in new Array[] { new[] { 1 }, new int?[] { 1, null }, new[] { "s" }, new object?[] { null } })
        {
            parameters["p"] = value;
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteCommandTextAsync(statement, parameters, TestTimeout.Token()));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
            await using var result = (DatabaseResultSet)await session.ExecuteCommandTextAsync("KEYSPACES", parameters, TestTimeout.Token());
            result.Columns.Count.ShouldBe(6);
        }
        (await database.ExistsAsync(session, new byte[] { 1 }, TestTimeout.Token())).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A SQL array scalar cannot cross the wire even under an unused name")]
    public async Task Execute_UnusedArrayCell_ShouldRefuseAndKeepSession()
    {
        await using var harness = await KeyValueServerHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();
        var parameters = new Dictionary<string, byte[]> { ["p"] = DatabaseValueCodec.EncodeComponent(new int[] { 1 }) };
        await client.SendAsync((ProtocolMessageType)KeyValueProtocolMessageType.Execute, new ProtocolExecuteMessage("KEYSPACES", parameters).Encode());
        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        client.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        error.Message.ShouldNotContain("CV02017:");
        await client.SendAsync((ProtocolMessageType)KeyValueProtocolMessageType.Execute, ProtocolExecuteMessage.Create("KEYSPACES").Encode());
        await client.ExpectAsync((ProtocolMessageType)KeyValueProtocolMessageType.ResultHeader);
        await client.ExpectAsync((ProtocolMessageType)KeyValueProtocolMessageType.ResultRow);
        await client.ExpectAsync((ProtocolMessageType)KeyValueProtocolMessageType.ResultComplete);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Argument inspection and binary-compatible arrays retain their CLR behavior")]
    public void Invoke_BinaryArgument_ShouldPreserveBytes()
    {
        var array = new[] { 1 };
        var arguments = new KeyValueArguments([array]);
        arguments.IsNull(0).ShouldBeFalse();
        arguments[0].ShouldBeSameAs(array);
        var binary = KeyValueFunction.Create<byte[], byte[]>("binary", bytes => bytes);
        binary.Invoke(new KeyValueArguments([new sbyte[] { -1 }])).ShouldBeOfType<byte[]>().ShouldBe(new byte[] { 255 });
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Scalar function declarations refuse array argument and result types")]
    public void Create_ArraySignature_ShouldReportUnsupportedType()
    {
        Should.Throw<DatabaseException>(() => new EchoKeyValueFunction("f", DatabaseType.Array, DatabaseType.Int64))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => new EchoKeyValueFunction("f", DatabaseType.Int64, DatabaseType.Array))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => KeyValueFunction.Create<int?[], long>("f", _ => 1L))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => KeyValueFunction.Create<int?[]>("f", () => new int?[] { 1, null }))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Direct function calls and requests refuse arrays before invocation")]
    public void Invoke_ArrayArgument_ShouldRefuseBeforeCallback()
    {
        var array = new int?[] { 1, null };
        var echo = new EchoKeyValueFunction("f", DatabaseType.Int64);
        Should.Throw<DatabaseException>(() => new KeyValueFunctionRequest("f", [array]))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => echo.Invoke(new KeyValueArguments([array])))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        echo.Calls.ShouldBe(0);
        echo.Invoke(new KeyValueArguments([1L])).ShouldBe(1L);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A callback returning an array fails its declared result contract")]
    public void Invoke_ArrayResult_ShouldReportResultMismatch()
    {
        var function = new ConstantKeyValueFunction("f", DatabaseType.Int64, () => new int?[] { 1, null });

        Should.Throw<DatabaseException>(() => function.Invoke(new KeyValueArguments([])))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02016");
    }
}
