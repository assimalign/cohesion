using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentUnicodeTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - PutAsync refuses invalid JSON and preserves the next valid write byte for byte")]
    [InlineData("\"\\uD800\"")]
    [InlineData("{\"v\":[\"x\\udfff\"]}")]
    [InlineData("\"\\uDC00\\uD800\"")]
    [InlineData("{\"v\":{\"\\uD800\":1}}")]
    [InlineData("\"\\ud800\\\\uDC00\"")]
    [InlineData("\"\\ud800\\n\\uDC00\"")]
    [InlineData("\"\\uD800\\uDBFF\"")]
    [InlineData("{\"v\":}")]
    [InlineData("{\"v\":1,\"\\u0076\":2}")]
    public async Task PutAsync_InvalidContent_ShouldRefuseAndRoundTripValidPairs(string json)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = DocumentDatabaseEngine.Create("unicode", new());
        var database = await engine.CreateDatabaseAsync("documents", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateCollectionAsync("items", token);
        byte[] valid = """{ "\uD83d\udE00": ["\uD800\uDC00", "😀", "\\uD800", "\uDBFF\uDFFF"] }"""u8.ToArray();

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await items.PutAsync(session, "one", Encoding.UTF8.GetBytes(json), cancellationToken: token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        error.InnerException.ShouldNotBeNull().ShouldBeAssignableTo<JsonException>();
        (await items.GetAsync(session, "one", token)).ShouldBeNull();
        await items.PutAsync(session, "one", valid, cancellationToken: token);
        (await items.GetAsync(session, "one", token)).ShouldNotBeNull().Content.ToArray().ShouldBe(valid);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - OQL refuses lone surrogates without changing any document")]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('first', 1), ('bad', '#')")]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('bad', $v)")]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('bad', {'v':[$v]})")]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('bad', {'#':1})")]
    [InlineData("UPDATE items SET v = '#'")]
    [InlineData("UPDATE items SET v = $v")]
    [InlineData("UPDATE items SET v = [$v]")]
    [InlineData("UPDATE items AS d SET d['#'] = 1")]
    [InlineData("UPSERT INTO items (KEY k, VALUE v) SELECT 'seed' AS k, $v AS v FROM items")]
    [InlineData("MERGE INTO items t USING ['seed'] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.v = $v")]
    [InlineData("MERGE INTO items t USING ['bad'] AS s ON KEY s WHEN NOT MATCHED THEN INSERT $v")]
    public async Task ExecuteAsync_InvalidUnicode_ShouldRefuseBeforeMutation(string statement)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = DocumentDatabaseEngine.Create("unicode", new());
        var database = await engine.CreateDatabaseAsync("documents", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateCollectionAsync("items", token);
        var original = await items.PutAsync(session, "seed", """{"v":"old"}"""u8.ToArray(), cancellationToken: token);
        var parameters = new Dictionary<string, object?> { ["v"] = "a\"b\uDC00" };
        string query = statement.Replace('#', '\uD800');

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(query, parameters, token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        (await items.GetAsync(session, "first", token)).ShouldBeNull();
        (await items.GetAsync(session, "bad", token)).ShouldBeNull();
        var saved = (await items.GetAsync(session, "seed", token)).ShouldNotBeNull();
        saved.Version.ShouldBe(original.Version);
        saved.Content.ToArray().ShouldBe(original.Content.ToArray());
        parameters["v"] = "a\"b😀\uFFFD";
        await session.ExecuteAsync("UPDATE items SET v = $v", parameters, token);
        (await items.GetAsync(session, "seed", token)).ShouldNotBeNull().Content.ToArray()
            .ShouldBe(Encoding.UTF8.GetBytes("{\"v\":\"a\\\"b😀\uFFFD\"}"));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - SELECT refuses an unpaired surrogate from a string parameter and serves the next statement")]
    public async Task ExecuteAsync_InvalidStringParameterResult_ShouldRefuseAndKeepSession()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = DocumentDatabaseEngine.Create("unicode", new());
        var database = await engine.CreateDatabaseAsync("documents", token);
        await using var session = await database.CreateSessionAsync(token);
        const string query = "SELECT RAW [$v] FROM [1] AS s";
        var parameters = new Dictionary<string, object?> { ["v"] = "a\"b\uD800" };

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(query, parameters, token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        parameters["v"] = "ok";
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, parameters, token);
        await using var rows = result.GetRowsAsync(token).GetAsyncEnumerator();
        (await rows.MoveNextAsync()).ShouldBeTrue();
        Encoding.UTF8.GetString(rows.Current.GetBytes(0).Span).ShouldBe("[\"ok\"]");
        (await rows.MoveNextAsync()).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - JSON parameters with invalid strings or names fail before decoding")]
    [InlineData("\"\\ud800\"")]
    [InlineData("[{\"k\":\"\\ud800\"}]")]
    [InlineData("{\"\\udfff\":1}")]
    public async Task ExecuteAsync_InvalidJsonParameter_ShouldReturnValueDiagnostic(string json)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = DocumentDatabaseEngine.Create("unicode", new());
        var database = await engine.CreateDatabaseAsync("documents", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateCollectionAsync("items", token);
        var original = await items.PutAsync(session, "seed", "{}"u8.ToArray(), cancellationToken: token);
        using var input = JsonDocument.Parse(json);
        var parameters = new Dictionary<string, object?> { ["v"] = input.RootElement };

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("UPDATE items SET v = $v", parameters, token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        (await items.GetAsync(session, "seed", token)).ShouldNotBeNull().Version.ShouldBe(original.Version);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UPDATE refuses invalid JSON strings from a registered function")]
    [InlineData("\"\\ud800\"")]
    [InlineData("{\"v\":\"\\udc00\"}")]
    public async Task ExecuteAsync_InvalidFunctionJson_ShouldReturnValueDiagnostic(string json)
    {
        // Arrange
        var token = CancellationToken.None;
        using var input = JsonDocument.Parse(json);
        var builder = DocumentDatabaseEngine.CreateBuilder("unicode");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, JsonElement>("payload", _ => input.RootElement));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("documents", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateCollectionAsync("items", token);
        var original = await items.PutAsync(session, "seed", "{}"u8.ToArray(), cancellationToken: token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("UPDATE items SET v = payload(1)", cancellationToken: token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        (await items.GetAsync(session, "seed", token)).ShouldNotBeNull().Version.ShouldBe(original.Version);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - An invalid replacement leaves the indexed version intact and permits replacement and deletion")]
    public async Task PutAsync_InvalidIndexedString_ShouldPreservePostingUntilNextWrite()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = DocumentDatabaseEngine.Create("unicode", new());
        var database = await engine.CreateDatabaseAsync("documents", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateCollectionAsync("items", token);
        var original = await items.PutAsync(session, "one", """{"v":"old"}"""u8.ToArray(), cancellationToken: token);
        await session.ExecuteAsync("CREATE INDEX by_v ON items(v)", cancellationToken: token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await items.PutAsync(session, "one", """{"v":"\uD800"}"""u8.ToArray(), original.Version, token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
        (await SeekAsync("old")).ShouldHaveSingleItem().Version.ShouldBe(original.Version.Value);
        var next = await items.PutAsync(session, "one", """{"v":"\uD83D\uDE00"}"""u8.ToArray(), original.Version, token);
        (await SeekAsync("old")).ShouldBeEmpty();
        (await SeekAsync("😀")).ShouldHaveSingleItem().Version.ShouldBe(next.Version.Value);
        (await items.DeleteAsync(session, "one", next.Version, token)).ShouldBeTrue();
        (await SeekAsync("😀")).ShouldBeEmpty();
        (await items.GetAsync(session, "one", token)).ShouldBeNull();

        async Task<IReadOnlyList<DocumentCatalogEntry>> SeekAsync(string value)
        {
            await using var transaction = await session.BeginTransactionAsync(token);
            var snapshot = transaction.Context.Snapshot;
            var collection = database.Catalog.FindCollection("items", snapshot).ShouldNotBeNull();
            return await database.Catalog.SearchIndexAsync(collection.Id, "by_v", value, true, value, true, snapshot, token);
        }
    }
}
