using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Documents.Language;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class ParameterBindingTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - Vector and spatial parameters and function result declarations are refused")]
    public async Task Execute_UnsupportedParameter_ShouldRefuseBeforeProcessingAndKeepSession()
    {
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("parameters", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        foreach (object value in new object[] { DatabaseVector.Create([1f]),
            DatabaseGeometry.Parse("POINT(1 2)"), DatabaseGeography.Parse("POINT(1 2)") })
        {
            var parameters = new Dictionary<string, object?> { ["v"] = value };
            foreach (string query in new[] { "SELECT $v FROM items", "SELECT * FROM items", "BEGIN" })
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, parameters, CancellationToken.None));
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
            }
            Should.Throw<Internal.DocumentCatalogException>(() => Internal.DocumentIndexPredicate.Compare("v", Internal.DocumentIndexComparison.Equal, parameters["v"])).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        }
        foreach (var type in new[] { DatabaseType.Vector, DatabaseType.Geometry, DatabaseType.Geography })
        {
            Should.Throw<DatabaseException>(() => new DocumentContextFunction(type))
                .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        }
        Refuse<DatabaseVector>();
        Refuse<DatabaseGeometry>();
        Refuse<DatabaseGeography>();

        static void Refuse<T>() => Should.Throw<DatabaseException>(() => DocumentScalarFunction.Create<T, string>("bad", _ => "v"))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");

        await collection.PutAsync(session, "next", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - CLR arrays are checked when an expression evaluates their value")]
    public async Task Execute_ArrayParameter_ShouldIgnoreUnusedValuesAndRefuseNonJsonInputs()
    {
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("parameters", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["v"] = new[] { 1 } };
        async Task<List<object?>> QueryAsync(string query)
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, parameters, CancellationToken.None);
            var values = new List<object?>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { values.Add(row.GetValue(0)); }
            return values;
        }

        (await QueryAsync("SELECT $v FROM items")).ShouldBeEmpty();
        await collection.PutAsync(session, "one", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);
        foreach (object value in new object[] { new[] { 1 }, new[] { "s" }, new object?[] { null }, new List<int> { 1 }, new int?[] { 1, null } })
        {
            parameters["v"] = value;
            var failure = await Should.ThrowAsync<DatabaseException>(() => QueryAsync("SELECT $v FROM items"));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
            (await QueryAsync("SELECT COUNT(*) FROM items")).ShouldHaveSingleItem().ShouldBe(1L);
        }
        await session.ExecuteAsync("BEGIN", parameters, CancellationToken.None);
        await session.ExecuteAsync("ROLLBACK", parameters, CancellationToken.None);
        Should.Throw<DatabaseException>(() => new DocumentContextFunction(DatabaseType.Array)).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        Should.Throw<DatabaseException>(() => DocumentScalarFunction.Create<int?[], string>("bad", _ => "v")).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        Should.Throw<Internal.DocumentCatalogException>(() => Internal.DocumentIndexPredicate.Compare("v", Internal.DocumentIndexComparison.Equal, parameters["v"])).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        await collection.PutAsync(session, "next", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Parameters: Unicode numeric names never bind matching map keys")]
    [InlineData("$\u0661")]
    [InlineData("@\u0661")]
    [InlineData("$1\u0661")]
    public async Task Execute_UnicodeNumericParameter_ShouldRejectBeforeBindingAsync(string reference)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("parameters", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("t", CancellationToken.None);
        await collection.PutAsync(session, "one", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);
        string query = $"SELECT {reference} AS value FROM t";
        var parameters = new Dictionary<string, object?> { [reference[1..]] = 7 };

        // Act
        var failure = await Should.ThrowAsync<DatabaseParseException>(async () =>
            await session.ExecuteAsync(query, parameters, CancellationToken.None));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD00002");
        diagnostic.Start.ShouldBe(7);
        diagnostic.End.ShouldBe(7 + reference.Length);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Parameters: a malformed typed request keeps its parse diagnostic")]
    public async Task Execute_MalformedTypedParameter_ShouldRejectParsingBeforeBindingAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("parameters", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var statement = (OqlQueryStatement)new OqlQueryParser().Parse("SELECT $1a FROM t");

        // Act
        var failure = await Should.ThrowAsync<DatabaseParseException>(async () =>
            await session.ExecuteAsync(new DocumentQueryRequest(statement), CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD00002");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Parameters: both sigils bind bare and sigiled ordinal keys")]
    [InlineData("$id", "id")]
    [InlineData("@id", "id")]
    [InlineData("$id", "@id")]
    [InlineData("@id", "$id")]
    [InlineData("$1", "1")]
    [InlineData("@1", "$1")]
    [InlineData("$01", "01")]
    [InlineData("$0", "0")]
    [InlineData("$9223372036854775808", "9223372036854775808")]
    [InlineData("$_x", "_x")]
    public async Task Execute_ParameterSpelling_ShouldBindSameValueAsync(string reference, string key)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("parameters", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("t", CancellationToken.None);
        await collection.PutAsync(session, "one", "{\"a\":1,\"b\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { [key] = 7, ["unused"] = new object() };
        var request = DocumentQueryRequest.FromOql($"SELECT {reference} AS value FROM t", parameters);

        // Act / Assert: a reusable typed request snapshots again for each execution.
        for (int expected = 7; expected <= 8; expected++)
        {
            parameters[key] = expected;
            var result = (DatabaseResultSet)await session.ExecuteAsync(request, CancellationToken.None);
            await using (result)
            {
                int count = 0;
                await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                {
                    row.GetInt32(0).ShouldBe(expected);
                    count++;
                }
                count.ShouldBe(1);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Parameters: a supplied null is bound")]
    public async Task Execute_NullParameter_ShouldReturnNullAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("parameters", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("t", CancellationToken.None);
        await collection.PutAsync(session, "one", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);

        // Act
        var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT $id AS value FROM t",
            new Dictionary<string, object?> { ["@id"] = null }, CancellationToken.None);

        // Assert
        await using (result)
        {
            int count = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                row.IsNull(0).ShouldBeTrue();
                count++;
            }
            count.ShouldBe(1);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Parameters: normalized key collisions and case mismatches are coded")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_AmbiguousOrWrongCaseKeys_ShouldRejectAsync(bool collision)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("parameters", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("t", CancellationToken.None);
        var parameters = collision
            ? new Dictionary<string, object?> { ["id"] = 1, ["@id"] = 2 }
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["ID"] = 1 };

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(collision ? "SELECT a FROM t" : "SELECT $id AS value FROM t", parameters, CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(collision ? "CD01009" : "CD01005");
        failure.Message.ShouldContain("id");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Parameters: missing values fail before empty input can hide them")]
    [InlineData("SELECT a FROM t WHERE b = $missing")]
    [InlineData("SELECT $missing AS value FROM t")]
    [InlineData("SELECT a FROM t ORDER BY $missing")]
    [InlineData("SELECT COUNT(*) AS total FROM t HAVING COUNT(*) > $missing")]
    public async Task Execute_UnboundParameterOverEmptyInput_ShouldFailBeforeRowsAsync(string query)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("parameters", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("t", CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD01005");
        failure.Message.ShouldContain("missing");
        diagnostic.Start.ShouldBe(query.IndexOf("missing", StringComparison.Ordinal) - 1);
        diagnostic.End.ShouldBe(diagnostic.Start + 8);
    }
}
