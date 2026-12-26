using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection(nameof(DocumentLikeCancellationCollection))]
public sealed class DocumentGroupMemoryTests
{
    private readonly ITestOutputHelper _output;

    public DocumentGroupMemoryTests(ITestOutputHelper output) { _output = output; }

    [Theory(DisplayName = "Cohesion Test [Documents] - Group aliases: shared payloads fit a one MiB grant")]
    [InlineData("string")]
    [InlineData("json")]
    [InlineData("view")]
    [InlineData("alternative")]
    [InlineData("alternative-json")]
    [InlineData("aliases")]
    [InlineData("groups")]
    [InlineData("computed")]
    [InlineData("computed-json")]
    public async Task Execute_SharedGroupAliasPayload_ShouldFitStatementBudgetAsync(string scenario)
    {
        // Arrange: the alternative is equal but independently owned; ninety-nine rows
        // then share it. Multiple terms/groups must also share the parameter payload. A computed key is a
        // new value for every row, and only the first one of a group stays.
        using var json = JsonDocument.Parse("{\"pad\":\"" + new string('p', 16000) + "\"}");
        var builder = DocumentDatabaseEngine.CreateBuilder("shared-group-alias");
        builder.Options.StatementMemoryBudget = 1024 * 1024;
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, string>("owned_key", _ => new string('p', 16000)));
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, JsonElement>("owned_json", _ => json.RootElement.Clone()));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        byte[] content = scenario == "view" ? Encoding.UTF8.GetBytes("{\"payload\":" + json.RootElement.GetRawText() + "}") : "{}"u8.ToArray();
        await collection.PutAsync(session, "a", content, cancellationToken: CancellationToken.None);
        var parameters = new Dictionary<string, object?>
        {
            ["v"] = scenario is "json" or "alternative-json" ? json.RootElement : new string('p', 16000),
            ["w"] = scenario == "alternative-json" ? json.RootElement.Clone() : new string('p', 16000),
        };
        string terms = scenario switch
        {
            "alternative" or "alternative-json" => "CASE WHEN x = 0 THEN @v ELSE @w END AS key",
            "view" => "payload AS key",
            "aliases" => "@v AS key, @v AS other",
            "groups" => "x AS member, @v AS key",
            "computed" => "owned_key(x) AS key",
            "computed-json" => "owned_json(x) AS key",
            _ => "@v AS key",
        };
        string query = "SELECT COUNT(*) FROM items UNNEST [" + string.Join(",", Enumerable.Range(0, 100)) + "] x GROUP BY " + terms;

        // Act
        await using var result = (await session.ExecuteAsync(query, parameters, CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();

        // Assert
        int rows = 0;
        long count = 0;
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { count += row.GetInt64(0); rows++; }
        count.ShouldBe(100L);
        rows.ShouldBe(scenario == "groups" ? 100 : 1);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Group aliases: reservations stay within three times a live payload lower bound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_SharedGroupAliasReservation_ShouldTrackLiveRepresentationsAsync(bool wrappers)
    {
        // Arrange: a larger grant records the old overcharge as well as the fixed peak.
        await using var engine = DocumentDatabaseEngine.Create("group-alias-reservation", new() { StatementMemoryBudget = 8 * 1024 * 1024 });
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        await collection.PutAsync(session, "a", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["v"] = new string('p', 16000) };
        string query = "SELECT COUNT(*) FROM items UNNEST [" + string.Join(",", Enumerable.Range(0, 100)) + "] x GROUP BY @v";
        long controlPeak = await MeasureAsync(query);

        // Act
        long peak = await MeasureAsync(query + " AS key" + (wrappers ? " GROUP AS g" : ""));

        // Assert: one UTF-16 key is retained. GROUP AS additionally owns one UTF-8
        // copy per wrapper and one per final array member while both coexist.
        // Excluding all metadata makes this stricter than 3x the complete live graph;
        // no process-wide GC delta determines the outcome.
        long livePayload = 16000L * 2 + (wrappers ? 2L * 100 * 16000 : 0);
        _output.WriteLine($"GROUP AS={wrappers}: control peak={controlPeak}; alias peak={peak}; live payload lower bound={livePayload}; bound=3x.");
        peak.ShouldBeLessThanOrEqualTo(3L * livePayload);

        ValueTask<long> MeasureAsync(string text) => database.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(CancellationToken.None);
            var request = DocumentQueryRequest.FromOql(text);
            await using (var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, parameters, CancellationToken.None))
            {
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { row.GetInt64(0).ShouldBe(100L); }
                memory.Bytes.ShouldBe(320L);
            }
            memory.Bytes.ShouldBe(0L);
            return memory.PeakBytes;
        }, CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Group aliases: independently owned payloads still exhaust the grant and release")]
    [InlineData("string")]
    [InlineData("json")]
    [InlineData("wrappers")]
    public async Task Execute_OwnedGroupAliasPayload_ShouldRefuseAndReleaseAsync(string scenario)
    {
        // Arrange: every row has a key of its own; wrappers serialize even a shared
        // string into separate JSON owners and a final array owner.
        var builder = DocumentDatabaseEngine.CreateBuilder("owned-group-alias");
        builder.Options.StatementMemoryBudget = 1024 * 1024;
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, string>("owned_key", number => number + new string('p', 16000)));
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, JsonElement>("owned_json", number =>
            JsonElement.Parse("{\"pad\":\"" + number + new string('p', 16000) + "\"}")));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        await collection.PutAsync(session, "a", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);
        string query = "SELECT COUNT(*) FROM items UNNEST [" + string.Join(",", Enumerable.Range(0, 100)) + "] x GROUP BY " +
            (scenario == "wrappers" ? "@v AS key GROUP AS g" : scenario == "json" ? "owned_json(x) AS key" : "owned_key(x) AS key");
        var parameters = new Dictionary<string, object?> { ["v"] = new string('p', 16000) };
        var request = DocumentQueryRequest.FromOql(query);

        // Act / Assert
        await database.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(CancellationToken.None);
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, parameters, CancellationToken.None));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
            memory.Bytes.ShouldBe(0L);
            return true;
        }, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - GROUP AS: wrapper retention exhausts the shared grant after ordinary grouping fits")]
    public async Task Execute_GroupWrapperBudget_ShouldRefuseAndReleaseAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("wrapper-budget", new() { StatementMemoryBudget = 8192 });
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        await collection.PutAsync(session, "a", Encoding.UTF8.GetBytes("{\"pad\":\"" + new string('p', 1200) + "\"}"), cancellationToken: CancellationToken.None);
        await using var control = (await session.ExecuteAsync("SELECT COUNT(*) FROM items UNNEST [1,2,3,4] x GROUP BY TRUE", cancellationToken: CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
        var request = DocumentQueryRequest.FromOql("SELECT ARRAY_LENGTH(g) FROM items UNNEST [1,2,3,4] x GROUP BY TRUE GROUP AS g");

        // Act / Assert
        await database.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(CancellationToken.None);
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, CancellationToken.None));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
            failure.Diagnostics[0].Start.ShouldNotBeNull();
            memory.Bytes.ShouldBe(0L);
            return true;
        }, CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - GROUP AS: reservations release on success projection failure and deterministic cancellation")]
    [InlineData("success")]
    [InlineData("projection")]
    [InlineData("cancel")]
    public async Task Execute_GroupWrapperLifetime_ShouldReleaseOnEveryExitAsync(string scenario)
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        await using var engine = DocumentDatabaseEngine.Create("wrapper-lifetime", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        await collection.PutAsync(session, "a", Encoding.UTF8.GetBytes("{\"pad\":\"" + new string('p', 1200) + "\"}"), cancellationToken: CancellationToken.None);
        long controlPeak = 0;
        var controlRequest = DocumentQueryRequest.FromOql("SELECT COUNT(*) FROM items GROUP BY TRUE");
        await database.RunAsync(session, async operation =>
        {
            await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database, operation, controlRequest.Statement, null, CancellationToken.None);
            controlPeak = operation.GetStatementMemory(CancellationToken.None).PeakBytes;
            return true;
        }, CancellationToken.None);
        string projection = scenario == "projection" ? "1/0" : "ARRAY_LENGTH(g)";
        var request = DocumentQueryRequest.FromOql("SELECT " + projection + " FROM items GROUP BY TRUE GROUP AS g");

        // Act / Assert
        await database.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(cancellation.Token);
            if (scenario == "cancel")
            { memory.RetentionObserved = () => { if (memory.Bytes > controlPeak + 128) { cancellation.Cancel(); } }; }
            if (scenario == "success")
            {
                await using var result = (await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, cancellation.Token)).ShouldBeAssignableTo<DatabaseResultSet>();
                memory.Bytes.ShouldBe(320L);
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { row.GetValue(0).ShouldBe(1L); }
            }
            else if (scenario == "cancel")
            {
                await Should.ThrowAsync<OperationCanceledException>(async () =>
                    await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, cancellation.Token));
                cancellation.IsCancellationRequested.ShouldBeTrue();
            }
            else
            {
                (await Should.ThrowAsync<DatabaseException>(async () =>
                    await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, cancellation.Token)))
                    .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02006");
            }
            memory.Bytes.ShouldBe(0L);
            return true;
        }, CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Groups: a grouped select needs no more memory for ten times as many rows")]
    [InlineData("SELECT COUNT(*) AS a, SUM(d.n) AS b, MIN(d.n) AS c, MAX(d.text) AS e, AVG(d.n) AS f, STDDEV(d.n) AS h, BOOL_AND(d.n > 0) AS i FROM items d")]
    [InlineData("SELECT MIN(DISTINCT d.n) AS a, MAX(DISTINCT d.n) AS b FROM items d")]
    [InlineData("SELECT BOOL_OR(DISTINCT d.n) AS a, STDDEV(DISTINCT MILLIS_TO_STR(d.n)) AS b FROM items d")]
    [InlineData("SELECT MAX([d.g]) AS a, COUNT([d.n]) AS b FROM items d GROUP BY [d.g]")]
    [InlineData("SELECT MAX([d.g]) AS a, COUNT([d.n]) AS b FROM items d WHERE EXISTS (SELECT RAW 1 FROM [1] AS z) GROUP BY [d.g]")]
    [InlineData("SELECT d.g AS g, COUNT(DISTINCT d.text) AS a, SUM(d.n) AS b FROM items d GROUP BY d.g HAVING COUNT(*) > 0 ORDER BY SUM(d.n) DESC")]
    [InlineData("SELECT COUNT(*) AS a FROM items d UNNEST d.tags AS t GROUP BY t")]
    [InlineData("SELECT MAX(o.o) AS a FROM items d JOIN items o ON META(o).id = d.next GROUP BY o.g")]
    [InlineData("SELECT COUNT(*) AS a FROM (SELECT d.g FROM items d) AS x GROUP BY x.g")]
    [InlineData("SELECT RAW (SELECT MAX(d.o) AS c FROM items d GROUP BY d.g) FROM [1] AS z")]
    [InlineData("SELECT SUM(COUNT(*)) OVER (ORDER BY d.g) AS a FROM items d GROUP BY d.g")]
    [InlineData("SELECT MIN(d.o) AS a FROM items d WHERE EXISTS (SELECT RAW 1 FROM [1] AS z) GROUP BY d.o")]
    public async Task Execute_MoreRows_ShouldNeedTheSameMemoryAsync(string statement)
    {
        // Arrange
        await using var small = await CreateAsync(400);
        await using var large = await CreateAsync(4000);

        // Act
        long few = await PeakAsync(small, statement);
        long many = await PeakAsync(large, statement);

        // Assert
        _output.WriteLine($"{few} and {many} bytes");
        many.ShouldBe(few);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Groups: very many groups take less memory than the statement pays for")]
    public async Task Execute_ManyGroups_ShouldPayForWhatTheyTakeAsync()
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, Execute_ManyGroups_ShouldPayForWhatTheyTakeAsync);
            return;
        }
        const int groups = 20_000;
        int calls = 0;
        long live = 0;
        long charged = 0;
        DocumentAggregateMemory? memory = null;
        var builder = DocumentDatabaseEngine.CreateBuilder("groups");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            // Every group but the last one is there when the last row arrives.
            if (++calls == groups) { (live, charged) = (LiveHeap.Read(), memory!.Bytes); }
            return number;
        }));
        builder.Functions.Add(DocumentAggregateFunction.Create<decimal, decimal, decimal>("tally", () => 0, (sum, number) => sum + number, sum => sum));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["numbers"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, groups))}]") };
        string[] cases =
        [
            "COUNT(*) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n",
            "COUNT(*), SUM(n), AVG(n), MIN(n), MAX(n) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n",
            "MIN(n) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n, n + 1, MILLIS_TO_STR(n)",
            "STDDEV(n) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n",
            "tally(n) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n",
            "COUNT(DISTINCT n) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n",
            "ARRAY_AGG(n) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n",
            "ARRAY_AGG([n, n]) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY {'a': n}",
            $"MAX({{'a': n, 'b': '{new string('x', 400)}'}}) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n",
            "COUNT(*) FROM $numbers AS n WHERE mark(n) >= 0 GROUP BY n AS k",
            // All rows are there before the first of them gets its group.
            "COUNT(*) FROM $numbers AS n GROUP BY mark(n) GROUP AS members",
        ];
        var failures = new List<string>();

        // Act
        foreach (string query in cases) { await MeasureAsync(query); }

        // Assert
        failures.ShouldBeEmpty();

        async Task MeasureAsync(string query)
        {
            calls = 0;
            var request = DocumentQueryRequest.FromOql("SELECT " + query + " LIMIT 1");
            long start = LiveHeap.Read();
            await database.RunAsync(session, async operation =>
            {
                memory = operation.GetStatementMemory(CancellationToken.None);
                await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, parameters, CancellationToken.None);
                return true;
            }, CancellationToken.None);
            long kept = live - start;
            string sample = $"{query}: {kept / groups} of {charged / groups} bytes per group";
            _output.WriteLine(sample);
            if (calls != groups || kept >= charged || kept < charged / 3) { failures.Add(sample); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Groups: a group keeps its values and not the documents they came from")]
    public async Task Execute_PartsOfDocuments_ShouldNotKeepTheDocumentsAsync()
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, Execute_PartsOfDocuments_ShouldNotKeepTheDocumentsAsync);
            return;
        }
        const int count = 40;
        const int width = 100_000;
        long live = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("parts");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            // All rows are read when HAVING looks at the first group.
            if (live == 0) { live = LiveHeap.Read(); }
            return number;
        }));
        builder.Functions.Add(DocumentAggregateFunction.Create<List<JsonElement>, JsonElement, decimal>("keep", () => [],
            (values, value) => { values.Add(value); return values; }, values => values.Count));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        for (int i = 0; i < count; i++)
        {
            await collection.PutAsync(session, $"{i:D3}", Encoding.UTF8.GetBytes($"{{\"k\":{i},\"o\":{{\"v\":{i}}},\"pad\":\"{new string('p', width)}\"}}"),
                cancellationToken: CancellationToken.None);
        }
        var parameters = new Dictionary<string, object?>
        {
            ["mixed"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, count).Select(i => $"{{\"v\":{i}}}"))},\"{new string('p', count * width)}\"]"),
        };
        string[] cases =
        [
            "SELECT COUNT(*) FROM items d GROUP BY d.o",
            "SELECT o FROM items d GROUP BY d.o AS o",
            "SELECT MIN(d.o), MAX(d.o) FROM items d GROUP BY d.k",
            "SELECT ARRAY_AGG(d.o) FROM items d",
            "SELECT ARRAY_AGG(DISTINCT d.o), COUNT(DISTINCT d.o) FROM items d",
            "SELECT keep(d.o) AS a, keep(DISTINCT d.o) AS b FROM items d",
            "SELECT MAX(d.o) FROM items d WHERE EXISTS (SELECT RAW 1 FROM [1] AS z) GROUP BY d.o",
            "SELECT MAX((SELECT RAW d.o FROM [1] AS z)) FROM items d GROUP BY d.o",
            "SELECT COUNT(CASE WHEN EXISTS (SELECT RAW 1 FROM [1] AS z WHERE d.k >= 0) THEN 1 END) FROM items d GROUP BY d.k",
            // The condition drops the long item of the temporary array.
            "SELECT COUNT(*) FROM ARRAY i FOR i IN $mixed END AS x WHERE x.v >= 0 GROUP BY x",
            "SELECT ARRAY_AGG(x), MIN(x) FROM ARRAY i FOR i IN $mixed END AS x WHERE x.v >= 0",
        ];
        var failures = new List<string>();

        // Act
        foreach (string query in cases)
        {
            live = 0;
            long start = LiveHeap.Read();
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(query + " HAVING mark(COUNT(*)) > 0", parameters, CancellationToken.None);
            string sample = $"{query}: {live - start} bytes";
            _output.WriteLine(sample);
            if (live == 0 || live - start > width) { failures.Add(sample); }
        }

        // Assert: one document or the whole array would already be more.
        failures.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Groups: an array of distinct values pays for each of them once")]
    public async Task Execute_ArrayOfDistinctValues_ShouldPayForEachOnceAsync()
    {
        // Arrange: a text of 1,000 characters takes 2,000 bytes, and 1,000 in the array that is shown.
        const int count = 50;
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(count, i => $"{{\"text\":\"{i:D4}{new string('x', 996)}\"}}");

        // Act
        long values = await PeakAsync(fixture, "SELECT RAW COUNT(DISTINCT d.text) FROM items d");
        long array = await PeakAsync(fixture, "SELECT RAW ARRAY_LENGTH(ARRAY_AGG(DISTINCT d.text)) FROM items d");

        // Assert
        _output.WriteLine($"{values} and {array} bytes");
        values.ShouldBeGreaterThan(count * 2000);
        (array - values).ShouldBeInRange(count * 1000, count * 1500);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Groups: a value of a row that GROUP AS keeps is not copied again")]
    public async Task Execute_ValueOfAKeptRow_ShouldNotBeCopiedAsync()
    {
        // Arrange
        const int width = 100_000;
        var parameters = new Dictionary<string, object?> { ["rows"] = JsonElement.Parse($"[{{\"o\":{{\"text\":\"{new string('x', width)}\"}}}}]") };

        // Act: the states of the group are complete when HAVING is asked.
        long count = (await ChargedAsync("SELECT RAW COUNT(d.o) FROM $rows AS d GROUP BY TRUE GROUP AS g HAVING mark(COUNT(*)) = 1", parameters)).ShouldHaveSingleItem();
        long greatest = (await ChargedAsync("SELECT RAW MAX(d.o) FROM $rows AS d GROUP BY TRUE GROUP AS g HAVING mark(COUNT(*)) = 1", parameters)).ShouldHaveSingleItem();

        // Assert
        _output.WriteLine($"{count} and {greatest} bytes");
        count.ShouldBeGreaterThan(width);
        (greatest - count).ShouldBeLessThan(width / 10);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Groups: a key is copied only when it is a part of a document that does not stay")]
    [InlineData("SELECT RAW COUNT(*) FROM items d GROUP BY [d.o]", "SELECT RAW COUNT([d.o]) FROM items d")]
    [InlineData("SELECT RAW COUNT(*) FROM items d GROUP BY d.o GROUP AS g", "SELECT RAW COUNT(d.o) FROM items d GROUP BY TRUE GROUP AS g")]
    public async Task Execute_KeyThatStays_ShouldNotBeCopiedAsync(string statement, string withoutKey)
    {
        // Arrange
        const int width = 1_000_000;
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(1, _ => $"{{\"o\":{{\"text\":\"{new string('x', width)}\"}}}}");

        // Act: the fewest bytes of three runs, because the pools of the runtime allocate only in the first.
        long keyed = await AllocatedAsync(statement);
        long expected = await AllocatedAsync(withoutKey);

        // Assert
        _output.WriteLine($"{keyed} and {expected} bytes");
        (keyed - expected).ShouldBeLessThan(width / 10);

        async Task<long> AllocatedAsync(string text)
        {
            long least = long.MaxValue;
            for (int run = 0; run < 3; run++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                await fixture.RowsAsync(text);
                least = Math.Min(least, GC.GetTotalAllocatedBytes(precise: true) - before);
            }
            return least;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Groups: every group pays for the name of its key")]
    public async Task Execute_NamedKey_ShouldPayForTheNameAsync()
    {
        // Arrange
        const int count = 400;
        await using var fixture = await CreateAsync(count);

        // Act
        long plain = await PeakAsync(fixture, "SELECT RAW COUNT(*) FROM items d GROUP BY d.n");
        long named = await PeakAsync(fixture, "SELECT RAW COUNT(*) FROM items d GROUP BY d.n AS k");

        // Assert: 64 bytes for the name, and 64 for the place of the value among those that groups can share.
        _output.WriteLine($"{plain} and {named} bytes");
        ((named - plain) / count).ShouldBe(128);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Groups: a group gives its memory back after its turn, unless a page or a window reads it later")]
    [InlineData("SELECT COUNT(*) AS c FROM $numbers AS n GROUP BY n HAVING mark(n) < 0", 1000, 0, 0.05)]
    [InlineData("SELECT ARRAY_AGG(n) AS c FROM $numbers AS n GROUP BY n HAVING mark(n) < 0", 1000, 0, 0.05)]
    [InlineData("SELECT COUNT(*) AS c FROM $numbers AS n GROUP BY n AS k HAVING mark(n) < 0", 1000, 0.1, 0.25)]
    [InlineData("SELECT COUNT(*) AS c FROM $numbers AS n GROUP BY n HAVING mark(n) >= 0 LIMIT 1", 1, 1, 1)]
    [InlineData("SELECT RAW COUNT(*) + 1 FROM $numbers AS n GROUP BY n HAVING mark(n) >= 0 ORDER BY n DESC LIMIT 1", 1000, 1, 1.05)]
    [InlineData("SELECT RAW SUM(COUNT(*)) OVER (ORDER BY n) FROM $numbers AS n GROUP BY n HAVING mark(n) >= 0", 1000, 1, 3)]
    public async Task Execute_GroupAfterItsTurn_ShouldGiveItsMemoryBackAsync(string statement, int turns, double atLeast, double atMost)
    {
        // Arrange: a key with a name can be shared by several groups, so its value is paid for until the end.
        const int groups = 1000;
        var parameters = new Dictionary<string, object?> { ["numbers"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, groups))}]") };

        // Act
        var charged = await ChargedAsync(statement, parameters);

        // Assert
        _output.WriteLine($"{charged[0]} bytes at the first turn and {charged[^1]} at the last");
        charged.Count.ShouldBe(turns);
        charged[0].ShouldBeGreaterThan(groups * 300L);
        ((double)charged[^1] / charged[0]).ShouldBeInRange(atLeast, atMost);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Groups: a group leaves the heap after its turn")]
    public async Task Execute_GroupsAfterTheirTurn_ShouldLeaveTheHeapAsync()
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, Execute_GroupsAfterTheirTurn_ShouldLeaveTheHeapAsync);
            return;
        }
        const int groups = 20_000;
        int calls = 0;
        var live = new long[2];
        var builder = DocumentDatabaseEngine.CreateBuilder("leaving");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            if (++calls is 1 or groups) { live[calls / groups] = LiveHeap.Read(); }
            return number;
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["numbers"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, groups))}]") };
        long start = LiveHeap.Read();

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT COUNT(*) AS c FROM $numbers AS n GROUP BY n HAVING mark(n) < 0", parameters, CancellationToken.None);

        // Assert
        _output.WriteLine($"{live[0] - start} bytes at the first turn and {live[1] - start} at the last");
        calls.ShouldBe(groups);
        (live[0] - start).ShouldBeGreaterThan(groups * 200L);
        (live[1] - start).ShouldBeLessThan((live[0] - start) / 10);
    }

    private static ValueTask<long> PeakAsync(DocumentAccessFixture fixture, string statement)
        => fixture.Database.RunAsync(fixture.Session, async operation =>
        {
            var request = DocumentQueryRequest.FromOql(statement);
            await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(fixture.Database, operation, request.Statement, null, CancellationToken.None);
            return operation.GetStatementMemory(CancellationToken.None).PeakBytes;
        }, CancellationToken.None);

    // What the statement has charged at each call of the function mark.
    private static async Task<List<long>> ChargedAsync(string statement, IReadOnlyDictionary<string, object?> parameters)
    {
        var charged = new List<long>();
        DocumentAggregateMemory? memory = null;
        var builder = DocumentDatabaseEngine.CreateBuilder("marks");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number => { charged.Add(memory!.Bytes); return number; }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var request = DocumentQueryRequest.FromOql(statement);
        await database.RunAsync(session, async operation =>
        {
            memory = operation.GetStatementMemory(CancellationToken.None);
            await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, parameters, CancellationToken.None);
            return true;
        }, CancellationToken.None);
        return charged;
    }

    // Every document takes the same number of bytes.
    private static async Task<DocumentAccessFixture> CreateAsync(int count)
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(count, i => $"{{\"n\":{1000 + i},\"g\":{i % 5},\"o\":{{\"v\":{i % 3}}},\"tags\":[1,2],\"next\":\"0007\",\"text\":\"t{i % 4}\"}}");
        return fixture;
    }
}
