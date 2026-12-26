using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentOwnedJsonTests
{
    private const int documentBytes = 100_000;
    private readonly ITestOutputHelper _output;

    public DocumentOwnedJsonTests(ITestOutputHelper output) => _output = output;

    [Fact(DisplayName = "Cohesion Test [Documents] - Projection: the live result fits its row charges")]
    public async Task ExecuteAsync_ProjectedJson_ShouldKeepOnlyTheChargedValues()
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, ExecuteAsync_ProjectedJson_ShouldKeepOnlyTheChargedValues);
            return;
        }
        var builder = DocumentDatabaseEngine.CreateBuilder("owned");
        builder.Functions.Add(DocumentScalarFunction.Create<JsonElement, JsonElement>("child_value",
            rows => rows[0].GetProperty("small")));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const int count = 40;
        await SeedAsync(session, count);
        var failures = new List<string>();

        // Act
        await MeasureAsync("SELECT d.small FROM c AS d", Small);
        await MeasureAsync("SELECT VALUE d.small FROM c AS d", Small);
        await MeasureAsync("SELECT d.small FROM c AS d ORDER BY d.k DESC LIMIT 5",
            (row, index) => Small(row, count - index - 1), 5);
        await MeasureAsync("SELECT d.items FROM c AS d", (row, index) =>
            row.GetString(0).ShouldBe($"[{{\"v\":{index}}},{{\"v\":{index}}}]"));
        await MeasureAsync("SELECT d.items[0] FROM c AS d", Small);
        await MeasureAsync("SELECT i FROM c AS d UNNEST d.items AS i", (row, index) => Small(row, index / 2), count * 2);
        await MeasureAsync("SELECT CASE WHEN d.k >= 0 THEN d.small END FROM c AS d", Small);
        await MeasureAsync("SELECT DISTINCT d.small FROM c AS d", Small);
        await MeasureAsync("SELECT d.small, COUNT(*) FROM c AS d GROUP BY d.small", (row, index) =>
        {
            Small(row, index);
            row.GetInt64(1).ShouldBe(1L);
        });
        await MeasureAsync("SELECT d.g, MIN(d.small) FROM c AS d GROUP BY d.g", (row, index) =>
        {
            row.GetInt32(0).ShouldBe(index);
            row.GetString(1).ShouldBe(SmallObject(index));
        });
        await MeasureAsync("SELECT q.small FROM (SELECT VALUE x FROM c AS x) AS q", Small);
        await MeasureAsync("SELECT d.small FROM c AS d WHERE EXISTS (SELECT VALUE 1 FROM [1] AS x)", Small);
        await MeasureAsync("SELECT LAG(d.small) OVER (ORDER BY d.k) FROM c AS d", (row, index) =>
        {
            if (index == 0) { row.IsNull(0).ShouldBeTrue(); }
            else { Small(row, index - 1); }
        });
        await MeasureAsync("SELECT d.small, ROW_NUMBER() OVER (ORDER BY d.k) FROM c AS d", (row, index) =>
        {
            Small(row, index);
            row.GetInt64(1).ShouldBe(index + 1L);
        });
        await MeasureAsync("SELECT b.small FROM c a JOIN c b ON META(b).id = META(a).id", Small);
        await MeasureAsync("SELECT b[0].small FROM c a NEST c b ON META(b).id = META(a).id", Small);
        string items = string.Join(",", Enumerable.Range(0, count).Select(SmallObject));
        string array = $"[{items},'{new string('p', documentBytes)}']";
        await MeasureAsync($"SELECT VALUE x FROM {array} AS x LIMIT {count}", Small);
        await MeasureAsync($"SELECT VALUE x FROM {array} AS x WHERE x.v >= 0 ORDER BY x.v", Small);
        await MeasureAsync("SELECT VALUE x FROM @items AS x WHERE x.v >= 0 ORDER BY x.v", Small,
            parameters: () => new Dictionary<string, object?> { ["items"] = JsonElement.Parse(array.Replace('\'', '"')) });
        await MeasureAsync("SELECT VALUE d FROM c AS d", Whole, minimum: count * documentBytes);
        await MeasureAsync("SELECT * FROM c AS d", Whole, minimum: count * documentBytes * 2);
        await MeasureAsync("UPDATE c d SET k = d.k RETURNING d.small, " +
            "child_value((SELECT VALUE d FROM [1] AS z)) AS nested", (row, index) =>
        {
            Small(row, index);
            row.GetString(1).ShouldBe(SmallObject(index));
        });

        // Assert
        failures.ShouldBeEmpty();

        static void Small(DatabaseRow row, int index) => row.GetString(0).ShouldBe(SmallObject(index));

        static void Whole(DatabaseRow row, int index)
        {
            var document = row.GetValue(0).ShouldBeOfType<JsonElement>();
            document.GetProperty("small").GetRawText().ShouldBe(SmallObject(index));
            document.GetRawText().Length.ShouldBe(documentBytes);
        }

        async Task MeasureAsync(string query, Action<DatabaseRow, int> check, int rows = count, long minimum = 1,
            Func<Dictionary<string, object?>>? parameters = null)
        {
            var request = DocumentQueryRequest.FromOql(query);
            var (before, charged) = await MeasureLiveAsync(database, session, request, check, rows, parameters);
            long kept = before - LiveHeap.Read();
            GC.KeepAlive(request);
            string label = query.Length > 150 ? query[..20] + "..." + query[^36..] : query;
            string sample = $"{label} kept {kept} B, charged {charged} B";
            _output.WriteLine(sample);
            if (kept < minimum || kept >= charged) { failures.Add(sample); }
        }
    }

    // The second heap reading is in the caller, after this frame and its result are gone.
    // Only the statement holds the parameters, so a result that shares them keeps them alive.
    private static async Task<(long Live, long Charged)> MeasureLiveAsync(DocumentDatabase database,
        DocumentDatabaseSession session, DocumentQueryRequest request, Action<DatabaseRow, int> check, int rows,
        Func<Dictionary<string, object?>>? parameters)
    {
        long charged = 0;
        await using var result = await database.RunAsync(session, async operation =>
        {
            var output = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database,
                operation, request.Statement, parameters?.Invoke(), CancellationToken.None);
            charged = operation.GetStatementMemory(CancellationToken.None).Bytes;
            return output;
        }, CancellationToken.None);
        int index = 0;
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { check(row, index++); }
        index.ShouldBe(rows);
        return (LiveHeap.Read(), charged);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Derived and compound queries: one input fits, two do not")]
    public async Task ExecuteAsync_OrderedBlocks_ShouldReleaseEachInputBeforeTheNext()
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, 48 * 1024 * 1024, ExecuteAsync_OrderedBlocks_ShouldReleaseEachInputBeforeTheNext);
            return;
        }
        const int count = 256;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            // Keep the files off the managed heap. The two inputs together need 51,200,000 bytes.
            await using var engine = DocumentDatabaseEngine.Create("blocks", new()
            {
                RootPath = directory.FullName,
                BufferPoolCapacity = 4 * 1024 * 1024,
            });
            var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await SeedAsync(session, count);
            const string block = "SELECT VALUE x FROM (SELECT VALUE d.small FROM c AS d ORDER BY d.k) AS x";

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                block + " UNION ALL " + block, cancellationToken: CancellationToken.None);

            // Assert
            int index = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                row.GetString(0).ShouldBe(SmallObject(index % count));
                index++;
            }
            index.ShouldBe(2 * count);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - JSON ownership: a copied subtree preserves the exact UTF-8 text")]
    public void Own_ClonedChild_ShouldPreserveRawJson()
    {
        // Arrange
        const string raw = """{"x":"\t\"\\\/\u0000\uD83D\uDE00", "x":[1.0,-0,1e2,{},[]]}""";
        var document = JsonElement.Parse("[" + raw + "]");
        var child = document[0];

        // Act
        var copy = DocumentJsonValue.Own(child);

        // Assert
        copy.GetRawText().ShouldBe(raw);
        (JsonMarshal.GetRawUtf8Value(copy) == JsonMarshal.GetRawUtf8Value(child)).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - JSON ownership: a copy accepts every depth that its source has")]
    public void Own_DeepJson_ShouldAcceptTheDepthOfItsSource()
    {
        // Arrange
        string raw = new string('[', 1_000) + "-0" + new string(']', 1_000);
        var options = new JsonDocumentOptions { MaxDepth = 1_001 };
        using var borrowed = JsonDocument.Parse(raw, options);
        var shared = JsonElement.Parse("[" + raw + "]", options)[0];

        // Act
        var fromBorrowed = DocumentJsonValue.Own(borrowed.RootElement);
        var fromShared = DocumentJsonValue.Own(shared);

        // Assert
        fromBorrowed.GetRawText().ShouldBe(raw);
        (JsonMarshal.GetRawUtf8Value(fromBorrowed) == JsonMarshal.GetRawUtf8Value(borrowed.RootElement)).ShouldBeFalse();
        fromShared.GetRawText().ShouldBe(raw);
        (JsonMarshal.GetRawUtf8Value(fromShared) == JsonMarshal.GetRawUtf8Value(shared)).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Projection: a budget for the small values alone does not cover their documents")]
    public async Task ExecuteAsync_BudgetForSmallValues_ShouldRefuseTheirDocuments()
    {
        // Arrange
        const int count = 100;
        await using var engine = DocumentDatabaseEngine.Create("small", new() { StatementMemoryBudget = count * 1_024 });
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, count);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("SELECT d.small FROM c AS d", cancellationToken: CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Projection: refuse a wide value before copying its bytes")]
    public async Task ExecuteAsync_InsufficientResultBudget_ShouldRefuseBeforeCopying()
    {
        // Arrange
        const int width = 512_000;
        long before = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("charge");
        builder.Options.StatementMemoryBudget = width + 16_384;
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            // The source is already read when the first expression runs.
            before = GC.GetAllocatedBytesForCurrentThread();
            return number;
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("c", CancellationToken.None);
        byte[] content = Encoding.UTF8.GetBytes("{\"wide\":[\"" + new string('p', width) + "\"],\"k\":1}");
        await collection.PutAsync(session, "a", content, cancellationToken: CancellationToken.None);
        var request = DocumentQueryRequest.FromOql("SELECT mark(d.k), d.wide FROM c d");
        long allocated = 0;

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await database.RunAsync(session, async operation =>
            {
                // Observe the synchronous projection failure before rollback can switch threads.
                try { return await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, CancellationToken.None); }
                finally { allocated = GC.GetAllocatedBytesForCurrentThread() - before; }
            }, CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        before.ShouldBeGreaterThan(0);
        allocated.ShouldBeInRange(0L, width - 1L);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - UNNEST and FIRST: a retained item releases its temporary array")]
    public async Task ExecuteAsync_IntermediateArrays_ShouldReleaseUnusedElements()
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, ExecuteAsync_IntermediateArrays_ShouldReleaseUnusedElements);
            return;
        }
        const int count = 40;
        long live = 0;
        int calls = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("frames");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            if (++calls == count) { live = LiveHeap.Read(); }
            return number;
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, count);
        var items = JsonElement.Parse("[{\"text\":\"" + new string('p', documentBytes) + "\"}]");
        var mixed = JsonElement.Parse("[" + string.Join(",", Enumerable.Range(0, count).Select(SmallObject)) +
            ",\"" + new string('p', 2 * count * documentBytes) + "\"]");
        var parameters = new Dictionary<string, object?> { ["items"] = items, ["item"] = items[0], ["mixed"] = mixed };
        string[] cases =
        [
            "SELECT mark(d.k) FROM c d UNNEST @items AS i",
            "SELECT mark(d.k) FROM c d UNNEST @items AS i WHERE EXISTS (SELECT VALUE 1 FROM [1] AS z)",
            "SELECT mark(d.k) FROM c d UNNEST [@item] AS i",
            "SELECT mark(d.k) FROM c d UNNEST (SELECT VALUE x FROM @items AS x) AS i",
            "SELECT mark(d.k) FROM c d UNNEST [d.small,d] AS i WHERE i.v >= 0",
            "SELECT mark(d.k) FROM c d UNNEST [d.small,d] AS i WHERE i.v >= 0 AND EXISTS (SELECT VALUE 1 FROM [1] AS z)",
            "SELECT mark(d.k) FROM (SELECT VALUE x FROM c x) AS d UNNEST [d.small,d] AS i WHERE i.v >= 0 ORDER BY d.k",
            "SELECT mark(COUNT(*)) FROM c d UNNEST @items AS i GROUP BY d.k",
            "SELECT mark(COUNT(*)) FROM c d UNNEST [@item] AS i GROUP BY d.k",
            "SELECT mark(COUNT(*)) FROM c d UNNEST [d.small,d] AS i WHERE i.v >= 0 GROUP BY d.k",
            "SELECT mark(COUNT(*)) FROM c d UNNEST [d.small,d] AS i WHERE i.v >= 0 AND EXISTS (SELECT VALUE 1 FROM [1] AS z) GROUP BY d.k",
            "SELECT mark(COUNT(*)) FROM c d GROUP BY FIRST x.small FOR x IN [d] END",
            "SELECT mark(COUNT(*)) FROM c d GROUP BY FIRST x.small FOR x IN (SELECT VALUE d FROM [1] AS z) END",
            "SELECT d.k FROM c d ORDER BY FIRST x.small FOR x IN [d] END, mark(d.k)",
            "SELECT d.k FROM c d ORDER BY FIRST x.small FOR x IN (SELECT VALUE d FROM [1] AS z) END, mark(d.k)",
            // The condition drops the long item of the temporary array.
            "SELECT mark(x.v) FROM ARRAY i FOR i IN @mixed END AS x WHERE x.v >= 0 GROUP BY x.v",
        ];
        var failures = new List<string>();

        // Act
        foreach (string query in cases) { await MeasureAsync(query); }

        // Assert
        failures.ShouldBeEmpty();

        async Task MeasureAsync(string query)
        {
            calls = 0;
            long start = LiveHeap.Read();
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, parameters, CancellationToken.None);
            long bytes = live - start;
            string sample = $"{query} kept {bytes} bytes at call {calls}";
            _output.WriteLine(sample);
            // The last call sees all source rows. Allow half as much again for staging,
            // but a temporary array per row would retain a second copy of every document.
            if (calls != count || bytes >= count * documentBytes * 3 / 2) { failures.Add(sample); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Projection: rows with the same value share its buffer")]
    [InlineData("SELECT b FROM c a JOIN c b ON META(b).id = '000'")]
    [InlineData("SELECT b FROM c a JOIN c b ON META(b).id = '000' ORDER BY a.k")]
    [InlineData("SELECT b FROM c a NEST c b ON META(b).id = '000'")]
    [InlineData("SELECT b FROM c a NEST c b ON META(b).id = '000' ORDER BY a.k")]
    [InlineData("SELECT (SELECT VALUE x FROM c x) FROM c a")]
    [InlineData("SELECT (SELECT VALUE x FROM c x) FROM c a ORDER BY a.k")]
    [InlineData("SELECT [1, 2] FROM c a")]
    [InlineData("SELECT [1, 2] FROM c a ORDER BY a.k")]
    public async Task ExecuteAsync_SharedValue_ShouldKeepOneBuffer(string query)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, 3);
        var values = new List<JsonElement>();

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: CancellationToken.None);
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            values.Add(row.GetValue(0).ShouldBeOfType<JsonElement>());
        }

        // Assert
        values.Count.ShouldBe(3);
        values.Count(value => JsonMarshal.GetRawUtf8Value(value) == JsonMarshal.GetRawUtf8Value(values[0])).ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UNNEST: an item of a temporary array is copied once for all of its rows")]
    [InlineData("c d", "", "GROUP BY i.small, n ORDER BY n DESC")]
    [InlineData("c d", "", "ORDER BY n DESC LIMIT 1000")]
    [InlineData("c d", " AND EXISTS (SELECT VALUE 1 FROM [1] AS z)", "GROUP BY i.small, n ORDER BY n DESC")]
    [InlineData("c d", " AND EXISTS (SELECT VALUE 1 FROM [1] AS z)", "ORDER BY n DESC LIMIT 1000")]
    [InlineData("(SELECT VALUE x FROM c x) AS d", "", "GROUP BY i.small, n ORDER BY n DESC")]
    [InlineData("(SELECT VALUE x FROM c x) AS d", "", "ORDER BY n DESC LIMIT 1000")]
    [InlineData("c b JOIN c d ON META(d).id = META(b).id", "", "GROUP BY i.small, n ORDER BY n DESC")]
    [InlineData("c b JOIN c d ON META(d).id = META(b).id", "", "ORDER BY n DESC LIMIT 1000")]
    public async Task ExecuteAsync_RepeatedItem_ShouldCopyItOnce(string source, string filter, string tail)
    {
        // Arrange
        const int rows = 1_000;
        await using var engine = DocumentDatabaseEngine.Create("repeated", new() { StatementMemoryBudget = 4 * 1024 * 1024 });
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, 1);
        var parameters = new Dictionary<string, object?>
        {
            ["numbers"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, rows))}]"),
        };

        // Act: a copy per row would need 100 MB.
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            $"SELECT i.small, n + 0 AS n FROM {source} UNNEST [d.small,d] AS i UNNEST @numbers AS n WHERE i.k = 0{filter} {tail}",
            parameters, CancellationToken.None);

        // Assert
        int expected = rows;
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            row.GetString(0).ShouldBe(SmallObject(0));
            row.GetInt32(1).ShouldBe(--expected);
        }
        expected.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UNNEST: the budget covers the retained items of a temporary array")]
    [InlineData("")]
    [InlineData(" WHERE EXISTS (SELECT VALUE 1 FROM [1] AS z)")]
    public async Task ExecuteAsync_TemporaryItems_ShouldChargeTheirCopies(string filter)
    {
        // Arrange
        const int count = 10;
        await using var engine = DocumentDatabaseEngine.Create("items", new() { StatementMemoryBudget = 4 * count * documentBytes });
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, count);

        // Act
        await using var fits = (DatabaseResultSet)await session.ExecuteAsync(
            $"SELECT i.k FROM c d UNNEST [d] AS i{filter} GROUP BY i.k GROUP AS members", cancellationToken: CancellationToken.None);
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            $"SELECT i.k FROM c d UNNEST [d,d,d,d] AS i{filter} GROUP BY i.k GROUP AS members", cancellationToken: CancellationToken.None));

        // Assert
        (await fits.GetRowsAsync(CancellationToken.None).CountAsync()).ShouldBe(count);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - ORDER BY: only the rows of the page copy their values")]
    public async Task ExecuteAsync_OrderedPage_ShouldCopyItsRowsOnly()
    {
        // Arrange
        const int count = 40;
        long before = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("page");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            // The first row is projected, and every document is already read.
            if (before == 0) { before = GC.GetAllocatedBytesForCurrentThread(); }
            return number;
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, count);
        var request = DocumentQueryRequest.FromOql("SELECT mark(d.k), d.pad FROM c d ORDER BY d.k DESC LIMIT 2");

        // Act
        long allocated = await AllocateAsync(database, session, request, () => before);

        // Assert
        before.ShouldBeGreaterThan(0);
        allocated.ShouldBeInRange(2L * documentBytes, 4L * documentBytes);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Projection: a value that fills its buffer is copied only when the buffer is lent")]
    [InlineData("d", "", 1)]
    [InlineData("d", " ORDER BY d.k LIMIT 1", 0)]
    [InlineData("d", " GROUP BY d, d.k", 0)]
    [InlineData("d.pad", " GROUP BY d.pad, d.k", 0)]
    [InlineData("part", " GROUP BY d.pad AS part, d.k", 0)]
    [InlineData("d.pad", " GROUP BY d.pad, d.k GROUP AS members", 1)]
    [InlineData("[d.pad]", "", 0)]
    [InlineData("{'pad': d.pad}", "", 0)]
    [InlineData("ARRAY x FOR x IN d.pad END", "", 0)]
    [InlineData("(SELECT VALUE z.pad FROM [d] AS z)", "", 0)]
    public async Task ExecuteAsync_WholeValue_ShouldCopyOnlyALentBuffer(string expression, string tail, int copies)
    {
        // Arrange
        long before = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("whole");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            // The value before this one is already built.
            before = GC.GetAllocatedBytesForCurrentThread();
            return number;
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, 1);
        var request = DocumentQueryRequest.FromOql($"SELECT {expression} AS v, mark(d.k) FROM c d{tail}");

        // Act
        long allocated = await AllocateAsync(database, session, request, () => before);

        // Assert: a stored document is lent until the next row. A page or a group keeps its own copy, and a key
        // of a group that keeps its rows is a part of the first one.
        before.ShouldBeGreaterThan(0);
        allocated.ShouldBeInRange(copies * (long)documentBytes, copies * (long)documentBytes + documentBytes / 2);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Parameter scan: a blocking stage shares the items of the parameter")]
    [InlineData("SELECT VALUE x.k FROM @items AS x ORDER BY x.k")]
    [InlineData("SELECT x.k FROM @items AS x GROUP BY x.k")]
    public async Task ExecuteAsync_BlockingParameterScan_ShouldNotCopyItems(string query)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("scan", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var request = DocumentQueryRequest.FromOql(query);
        var parameters = new Dictionary<string, object?>
        {
            ["items"] = JsonElement.Parse($"[{{\"k\":1,\"pad\":\"{new string('p', documentBytes)}\"}}]"),
        };

        // Act
        long allocated = await AllocateAsync(database, session, request, parameters: parameters);

        // Assert
        allocated.ShouldBeInRange(1L, documentBytes / 2);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Grouping: the groups of one document share the copy of a key")]
    public async Task ExecuteAsync_GroupsOfOneDocument_ShouldCopyTheKeyOnce()
    {
        // Arrange
        const int groups = 100;
        await using var engine = DocumentDatabaseEngine.Create("keys", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, 1);
        var request = DocumentQueryRequest.FromOql("SELECT n, COUNT(*) FROM c d UNNEST @numbers AS n GROUP BY n, d.pad");
        var parameters = new Dictionary<string, object?>
        {
            ["numbers"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, groups))}]"),
        };

        // Act
        long allocated = await AllocateAsync(database, session, request, parameters: parameters);

        // Assert
        allocated.ShouldBeInRange(documentBytes, 10L * documentBytes);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - UNNEST: an item that lies in the retained document is not copied")]
    public async Task ExecuteAsync_ItemOfRetainedDocument_ShouldNotCopyIt()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("inside", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session, 1);
        var lent = DocumentQueryRequest.FromOql("SELECT d.k FROM c d");
        var kept = DocumentQueryRequest.FromOql("SELECT COUNT(d.k) OVER () FROM c d");
        var path = DocumentQueryRequest.FromOql("SELECT COUNT(d.k) OVER () FROM c d UNNEST d.pad AS i");
        var computed = DocumentQueryRequest.FromOql("SELECT COUNT(d.k) OVER () FROM c d UNNEST CASE WHEN d.k = 0 THEN d.pad END AS i");
        foreach (var request in new[] { lent, kept, path, computed }) { await AllocateAsync(database, session, request); }

        // Act
        long ofLent = await AllocateAsync(database, session, lent);
        long ofKept = await AllocateAsync(database, session, kept);
        long ofPath = await AllocateAsync(database, session, path);
        long ofComputed = await AllocateAsync(database, session, computed);

        // Assert: a window keeps one copy of the document, and the item is a part of that copy.
        (ofKept - ofLent).ShouldBeInRange(documentBytes / 2, documentBytes * 3L / 2);
        (ofPath - ofKept).ShouldBeLessThan(documentBytes / 2);
        (ofComputed - ofKept).ShouldBeLessThan(documentBytes / 2);
    }

    // Reads the counter inside the operation. Its commit can continue on another thread.
    private static async Task<long> AllocateAsync(DocumentDatabase database, DocumentDatabaseSession session,
        DocumentQueryRequest request, Func<long>? before = null, Dictionary<string, object?>? parameters = null)
    {
        long allocated = 0;
        await using var result = await database.RunAsync(session, async operation =>
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            var output = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database,
                operation, request.Statement, parameters, CancellationToken.None);
            allocated = GC.GetAllocatedBytesForCurrentThread() - (before?.Invoke() ?? start);
            return output;
        }, CancellationToken.None);
        return allocated;
    }

    private static string SmallObject(int index) => $"{{\"v\":{index}}}";

    private static async Task SeedAsync(DocumentDatabaseSession session, int count)
    {
        var collection = await session.CreateCollectionAsync("c", CancellationToken.None);
        for (int index = 0; index < count; index++)
        {
            string item = SmallObject(index);
            string prefix = $"{{\"k\":{index},\"g\":{index},\"small\":{item},\"items\":[{item},{item}],\"pad\":[\"";
            byte[] content = Encoding.UTF8.GetBytes(prefix + new string('p', documentBytes - prefix.Length - 3) + "\"]}");
            await collection.PutAsync(session, index.ToString("D3", CultureInfo.InvariantCulture), content,
                cancellationToken: CancellationToken.None);
        }
    }
}
