using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A select that needs only the number, the ids or the versions of its documents reads none of them.
/// </summary>
public sealed class DocumentCatalogAnswerTests
{
    private const string notRead = "content=not_read";

    private readonly ITestOutputHelper _output;

    public DocumentCatalogAnswerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // Each statement runs again with a condition that is true for every document and reads it.
    [Theory(DisplayName = "Cohesion Test [Documents] - Catalog answers: a select without a field reads no document")]
    [InlineData("SELECT COUNT(*) AS c FROM items d WHERE {0}")]
    [InlineData("SELECT RAW COUNT(*) FROM items WHERE {0}")]
    [InlineData("SELECT META(d).id FROM items d WHERE {0}")]
    [InlineData("SELECT META().id FROM items d WHERE {0}")]
    [InlineData("SELECT META(d).version, META(d).id FROM items d WHERE {0}")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE {0} AND META(d).id > '0031'")]
    [InlineData("SELECT META(d).id FROM items d WHERE {0} AND META(d).id IN ['0003','0001','none']")]
    [InlineData("SELECT META(d).id FROM items d WHERE {0} AND META(d).id LIKE '%7'")]
    [InlineData("SELECT META(d).id FROM items d WHERE {0} AND ANY x IN ['7','8'] SATISFIES META(d).id LIKE '%' || x END")]
    [InlineData("SELECT ARRAY x || META(d).id FOR x IN ['a','b'] WHEN x != 'b' END AS a FROM items d WHERE {0}")]
    [InlineData("SELECT COUNT(META(d).id) AS c, MIN(META(d).id) AS l, MAX(META(d).id) AS h FROM items d WHERE {0} AND META(d).id < '0020'")]
    [InlineData("SELECT META(d).id FROM items d WHERE {0} ORDER BY META(d).id DESC LIMIT 5 OFFSET 2")]
    [InlineData("SELECT META(d).id AS k FROM items d WHERE {0} ORDER BY k DESC LIMIT 5")]
    [InlineData("SELECT META(d).id AS k FROM items d WHERE {0} ORDER BY SUBSTR(META(d).id, 3), k")]
    [InlineData("SELECT SUBSTR(META(d).id, 3) AS k FROM items d WHERE {0} ORDER BY META(d).version DESC LIMIT 3")]
    [InlineData("SELECT DISTINCT SUBSTR(META(d).id, 3) AS k FROM items d WHERE {0} ORDER BY k")]
    [InlineData("SELECT (SELECT RAW META(d).id FROM [0] AS z) AS v FROM items d WHERE {0} GROUP BY META(d).id")]
    [InlineData("SELECT k, COUNT(*) AS c FROM items d WHERE {0} GROUP BY SUBSTR(META(d).id, 3) AS k HAVING COUNT(*) > 1 ORDER BY k, c")]
    [InlineData("SELECT SUBSTR(META(d).id, 3) AS k, COUNT(*) AS c FROM items d WHERE {0} GROUP BY SUBSTR(META(d).id, 3) ORDER BY c DESC, k LIMIT 3")]
    [InlineData("SELECT n, COUNT(n) AS c, MAX(n) AS m FROM items d WHERE {0} GROUP BY SUBSTR(META(d).id, 0, 3) AS n ORDER BY n")]
    [InlineData("SELECT k, k[0] AS f, ARRAY_AGG(META(d).id) AS a FROM items d WHERE {0} GROUP BY [SUBSTR(META(d).id, 3)] AS k HAVING k[0] < '4' ORDER BY k DESC LIMIT 3")]
    [InlineData("SELECT META(d).id, ROW_NUMBER() OVER (ORDER BY META(d).id DESC) AS r, COUNT(*) OVER () AS c FROM items d WHERE {0}")]
    [InlineData("SELECT k, ROW_NUMBER() OVER (ORDER BY k DESC) AS r FROM items d WHERE {0} GROUP BY SUBSTR(META(d).id, 3) AS k")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE {0} AND META(d).id < '0005' UNION ALL SELECT RAW META(e).id FROM items e WHERE META(e).id > '0036'")]
    [InlineData("SELECT z.k AS k FROM (SELECT META(d).id AS k FROM items d WHERE {0}) AS z WHERE z.k LIKE '%3'")]
    [InlineData("SELECT META(d).id, (SELECT RAW COUNT(*) FROM items e WHERE META(e).id < META(d).id) AS c FROM items d WHERE {0} AND META(d).id < '0004'")]
    [InlineData("SELECT META(d).id FROM items d WHERE {0} AND EXISTS (SELECT 1 AS one FROM items e WHERE META(e).id = META(d).id || '')")]
    [InlineData("SELECT META(d).id FROM items d WHERE {0} AND META(d).id IN (SELECT RAW META(e).id FROM items e WHERE META(e).id >= '0033')")]
    public async Task ExecuteAsync_SelectNeedsNoContent_ShouldReadNoDocument(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        string plain = string.Format(statement, "TRUE");
        string reading = string.Format(statement, "(d.n IS NOT MISSING OR d.n IS MISSING)").Replace("items WHERE (d.n", "items d WHERE (d.n");

        // Act
        var rows = await fixture.RowsAsync(plain);
        long read = fixture.Session.LastQueryDocumentsRead;
        var expected = await fixture.RowsAsync(reading);

        // Assert
        _output.WriteLine($"{rows.Count} rows, {read} read, {fixture.Session.LastQueryDocumentsRead} with a field: {plain}");
        rows.ShouldNotBeEmpty();
        rows.ShouldBe(expected);
        read.ShouldBe(0);
        fixture.Session.LastQueryDocumentsRead.ShouldBeGreaterThan(0);
        (await fixture.ExplainAsync(plain)).ShouldContain(node => node.Detail != null && node.Detail.EndsWith(notRead, StringComparison.Ordinal));
    }

    // Each of these has the look of an answer without a field and needs one.
    [Theory(DisplayName = "Cohesion Test [Documents] - Catalog answers: a select that needs a field reads its documents")]
    [InlineData("SELECT COUNT(n) AS c FROM items", 40, "40")]
    [InlineData("SELECT COUNT(d) AS c FROM items d", 40, "40")]
    [InlineData("SELECT COUNT(DISTINCT d.g) AS c FROM items d", 40, "4")]
    [InlineData("SELECT COUNT(*) AS c FROM items d WHERE d.g = 1", 40, "10")]
    [InlineData("SELECT COUNT(*) AS c FROM items d WHERE id < 5", 40, "5")]
    [InlineData("SELECT META(d).id FROM items d ORDER BY d.n DESC LIMIT 1", 40, "0039")]
    [InlineData("SELECT META(d).id AS k FROM items d ORDER BY n DESC LIMIT 1", 40, "0039")]
    [InlineData("SELECT META(d).id AS n FROM items d ORDER BY n DESC, d.g LIMIT 1", 40, "0039")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY d.g ORDER BY c LIMIT 1", 40, "10")]
    [InlineData("SELECT MAX(n) AS m FROM items d WHERE META(d).id < '0004' GROUP BY SUBSTR(META(d).id, 0, 3) AS k", 4, "3")]
    [InlineData("SELECT k, n AS n FROM items d WHERE META(d).id = '0002' GROUP BY META(d).id AS k, d.n AS n", 1, "0002 2")]
    [InlineData("SELECT n, COUNT(*) AS c FROM items d WHERE n = 2 GROUP BY META(d).id AS n", 40, "0002 1")]
    [InlineData("SELECT COUNT(*) AS c FROM items d HAVING MAX(d.n) = 39", 40, "40")]
    [InlineData("SELECT RAW d FROM items d WHERE META(d).id = '0002'", 1, "{\"id\":2,\"n\":2,\"g\":2}")]
    [InlineData("SELECT * FROM items WHERE META(items).id = '0002'", 1, "{\"id\":2,\"n\":2,\"g\":2}")]
    [InlineData("SELECT RAW ARRAY_LENGTH(rows) FROM items d WHERE META(d).id < '0002' GROUP BY 1 GROUP AS rows", 2, "2")]
    [InlineData("SELECT RAW (SELECT RAW r.d.n FROM rows AS r) FROM items d WHERE META(d).id < '0002' GROUP BY 1 GROUP AS rows", 2, "[0,1]")]
    [InlineData("SELECT META(d).id, SUM(d.n) OVER () AS s FROM items d WHERE META(d).id = '0002'", 1, "0002 2")]
    [InlineData("SELECT META(d).id FROM items d WHERE META(d).id < '0005' AND ANY x IN [2] SATISFIES x = n END", 5, "0002")]
    [InlineData("SELECT META(d).id FROM items d WHERE META(d).id < '0005' AND ANY n IN [d.n] SATISFIES n = 2 END", 5, "0002")]
    [InlineData("SELECT META(d).id, x AS x FROM items d UNNEST [d.g] AS x WHERE META(d).id = '0003'", 1, "0003 3")]
    [InlineData("SELECT META(d).id, (SELECT RAW d.n FROM [0] AS z) AS v FROM items d WHERE META(d).id = '0002'", 1, "0002 [2]")]
    [InlineData("SELECT META(d).id, (SELECT RAW x.n FROM d AS x) AS v FROM items AS d WHERE META(d).id = '0002'", 1, "0002 [2]")]
    [InlineData("SELECT META(d).id, (SELECT RAW (SELECT RAW d.n FROM [0] AS y) FROM [0] AS z) AS v FROM items d WHERE META(d).id = '0002'", 1, "0002 [[2]]")]
    [InlineData("SELECT META(d).id, (SELECT RAW x FROM d.list AS x) AS v FROM items AS d WHERE META(d).id = '0002'", 1, "0002 []")]
    [InlineData("SELECT META(d).id, d.g, (SELECT RAW d.n FROM items d WHERE META(d).id = '0003') AS v FROM items d WHERE META(d).id = '0002'", 2, "0002 2 [3]")]
    [InlineData("SELECT META(d).id FROM items d JOIN items e ON META(e).id = META(d).id WHERE META(d).id = '0002'", 2, "0002")]
    public async Task ExecuteAsync_SelectNeedsContent_ShouldReadTheDocuments(string statement, int read, string row)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);
        long found = fixture.Session.LastQueryDocumentsRead;

        // Assert
        _output.WriteLine($"{found} read, {string.Join(" | ", rows)}: {statement}");
        rows.ShouldBe([row]);
        found.ShouldBe(read);
        (await fixture.ExplainAsync(statement)).ShouldNotContain(node => node.Detail != null && node.Detail.Contains(notRead));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Catalog answers: a subquery reads the source whose fields it uses and not the other one")]
    public async Task ExecuteAsync_SubqueryUsesTheFieldOfAnotherSource_ShouldReadThatSourceOnly()
    {
        // Arrange: ten documents name a document of the collection.
        await using var fixture = await CreateAsync();
        var refs = await fixture.Session.CreateCollectionAsync("refs", CancellationToken.None);
        await fixture.FillAsync(refs, 10, i => $"{{\"to\":\"{i * 3:D4}\"}}");

        // Act
        var used = await fixture.RowsAsync("SELECT COUNT(*) AS c FROM refs r WHERE EXISTS (SELECT 1 AS one FROM items d WHERE META(d).id = r.to)");
        long read = fixture.Session.LastQueryDocumentsRead;
        var free = await fixture.RowsAsync("SELECT COUNT(*) AS c FROM items d WHERE META(d).id NOT IN (SELECT RAW r.to FROM refs r)");

        // Assert: only the documents of the other collection were read.
        used.ShouldBe(["10"]);
        read.ShouldBe(10);
        free.ShouldBe(["30"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(10);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Catalog answers: a full-text search reads the documents that it finds")]
    public async Task ExecuteAsync_SelectSearches_ShouldReadTheDocuments()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_text ON items (text) USING FTS");
        await fixture.PutAsync("0100", "{\"text\":\"one word\"}");
        const string statement = "SELECT META(d).id FROM items d WHERE SEARCH(d.text, 'word')";

        // Act
        var rows = await fixture.RowsAsync(statement);
        long read = fixture.Session.LastQueryDocumentsRead;

        // Assert
        rows.ShouldBe(["0100"]);
        read.ShouldBe(1);
        (await fixture.ExplainAsync(statement)).ShouldNotContain(node => node.Detail != null && node.Detail.Contains(notRead));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Catalog answers: INSERT takes ids from a select that reads no document")]
    public async Task ExecuteAsync_InsertSelectsIds_ShouldReadNoDocument()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.Session.CreateCollectionAsync("ids", CancellationToken.None);

        // Act
        await fixture.ExecuteAsync("INSERT INTO ids (KEY k, VALUE v) SELECT META(d).id AS k, {'of': META(d).id} AS v FROM items d WHERE META(d).id < '0003'");
        long read = fixture.Session.LastQueryDocumentsRead;

        // Assert
        read.ShouldBe(0);
        (await fixture.RowsAsync("SELECT META(i).id, i.of FROM ids i")).ShouldBe(["0000 0000", "0001 0001", "0002 0002"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Catalog answers: a document that was not read is no document without fields")]
    [InlineData("d.n")]
    [InlineData("n")]
    [InlineData("d")]
    [InlineData("d.n IS MISSING")]
    public void Evaluate_DocumentWasNotRead_ShouldThrow(string expression)
    {
        // Arrange
        var query = (OqlSelectExpression)DocumentQueryRequest.FromOql($"SELECT RAW {expression} FROM items d").Statement.Expression;
        var evaluator = new DocumentExpressionEvaluator("d", null, CancellationToken.None);

        // Act
        var evaluate = () => evaluator.Evaluate(query.Projections[0].Expression, new DocumentEvaluationContext(default, "0001", 1));

        // Assert
        Should.Throw<UnreachableException>(evaluate);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Catalog answers: a transaction counts its own writes and its own snapshot")]
    public async Task ExecuteAsync_WritesArePending_ShouldAnswerForTheSnapshotOfTheStatement()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string count = "SELECT COUNT(*) AS c, MAX(META(d).id) AS m FROM items d";
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        await using var before = await other.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (await fixture.RowsAsync(count, session: other)).ShouldBe(["40 0039"]);

        // Act
        await using var writing = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        await fixture.PutAsync("0100", "{\"n\":1}");
        await fixture.PutAsync("0101", "{\"n\":1}");
        await fixture.ExecuteAsync("DELETE FROM items d WHERE META(d).id IN ['0001','0002','0003','0101']");
        await fixture.ExecuteAsync("UPDATE items d SET d.n = 0 WHERE META(d).id = '0039'");
        var pending = await fixture.RowsAsync(count);
        var unseen = await fixture.RowsAsync(count, session: other);
        await writing.CommitAsync(CancellationToken.None);
        var old = await fixture.RowsAsync(count, session: other);
        await before.CommitAsync(CancellationToken.None);
        var committed = await fixture.RowsAsync(count, session: other);

        // Assert
        pending.ShouldBe(["38 0100"]);
        unseen.ShouldBe(["40 0039"]);
        old.ShouldBe(["40 0039"]);
        committed.ShouldBe(["38 0100"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Catalog answers: the memory of the statement has no part of the documents")]
    [InlineData("SELECT COUNT(*) AS c FROM items d", 1)]
    [InlineData("SELECT META(d).id FROM items d ORDER BY META(d).version DESC", 12)]
    [InlineData("SELECT META(d).id, ROW_NUMBER() OVER (ORDER BY META(d).id) AS r FROM items d", 12)]
    public async Task ExecuteAsync_DocumentsAreLargerThanTheBudget_ShouldAnswer(string statement, int count)
    {
        // Arrange: each document is larger than the memory of a statement.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 20_000 });
        await fixture.FillAsync(12, i => $"{{\"pad\":\"{new string('p', 30_000)}\"}}");

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.Count.ShouldBe(count);
        (await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync("SELECT d.n FROM items d")))
            .Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CD05018");
    }

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(40, i => $"{{\"id\":{i},\"n\":{i},\"g\":{i % 4}}}");
        return fixture;
    }
}
