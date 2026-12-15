using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

public sealed class KeyValueVectorRefusalTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Vector parameters fail even when unused and preserve the session")]
    [InlineData("KEYSPACES")]
    [InlineData("GET @p")]
    [InlineData("CALL missing @p")]
    public async Task ExecuteCommandTextAsync_VectorParameter_ShouldLeaveSessionUsable(string statement)
    {
        await using var engine = KeyValueDatabaseEngine.Create("vectors", new KeyValueDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("data", TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        var parameters = new Dictionary<string, object?> { ["p"] = DatabaseVector.Create([1f]) };

        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteCommandTextAsync(statement, parameters, TestTimeout.Token()));

        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        (await database.ExistsAsync(session, new byte[] { 1 }, TestTimeout.Token())).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Spatial metadata is unsupported for both arguments and results")]
    [InlineData(DatabaseType.Geometry)]
    [InlineData(DatabaseType.Geography)]
    public void Create_SpatialSignature_ShouldRefuse(DatabaseType type)
    {
        Should.Throw<DatabaseException>(() => new EchoKeyValueFunction("f", type, DatabaseType.Int64))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => new EchoKeyValueFunction("f", DatabaseType.Int64, type))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Scalar function declarations refuse vector argument and result types")]
    public void Create_VectorSignature_ShouldReportUnsupportedType()
    {
        Should.Throw<DatabaseException>(() => new EchoKeyValueFunction("f", DatabaseType.Vector, DatabaseType.Int64))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => new EchoKeyValueFunction("f", DatabaseType.Int64, DatabaseType.Vector))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => KeyValueFunction.Create<DatabaseVector, long>("f", _ => 1L))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => KeyValueFunction.Create<DatabaseVector>("f", () => DatabaseVector.Create([1f])))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Direct function calls and requests refuse vectors before invocation")]
    public void Invoke_VectorArgument_ShouldRefuseBeforeCallback()
    {
        var vector = DatabaseVector.Create([1f]);
        var echo = new EchoKeyValueFunction("f", DatabaseType.Int64);
        Should.Throw<DatabaseException>(() => new KeyValueFunctionRequest("f", [vector]))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        Should.Throw<DatabaseException>(() => echo.Invoke(new KeyValueArguments([vector])))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02017");
        echo.Calls.ShouldBe(0);
        echo.Invoke(new KeyValueArguments([1L])).ShouldBe(1L);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A callback returning a vector fails its declared result contract")]
    public void Invoke_VectorResult_ShouldReportResultMismatch()
    {
        var function = new ConstantKeyValueFunction("f", DatabaseType.Int64, () => DatabaseVector.Create([1f]));

        Should.Throw<DatabaseException>(() => function.Invoke(new KeyValueArguments([])))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV02016");
    }
}
