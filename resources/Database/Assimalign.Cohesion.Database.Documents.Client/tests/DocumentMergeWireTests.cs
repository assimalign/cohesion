using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

public sealed class DocumentMergeWireTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Client] - MERGE: mixed actions preserve image metadata and total affected count")]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task QueryAsync_MixedMergeActions_ShouldReturnPreAndPostImagesAsync(bool tcp, bool lookup)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.CreateCollectionAsync("items", harness.Token);
        await connection.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a',{n:1}),('b',{n:2})", cancellationToken: harness.Token);
        var original = (await connection.GetAsync("items", "b", harness.Token)).ShouldNotBeNull();
        string statement = "MERGE INTO items t USING [{k:'a',n:3},{k:'b',n:4},{k:'c',n:5}] AS s ON " +
            (lookup ? "KEY s.k" : "META(t).id = s.k") +
            " WHEN MATCHED THEN UPDATE SET t.n = s.n WHERE s.k = 'a' WHEN MATCHED THEN DELETE WHERE s.k = 'b'" +
            " WHEN NOT MATCHED THEN INSERT " + (lookup ? "{n:s.n}" : "(KEY s.k, VALUE {n:s.n})") +
            " RETURNING META(t).id AS id, META(t).version AS v, t.n AS n";

        // Act
        var result = await connection.QueryAsync(statement, cancellationToken: harness.Token);

        // Assert
        result.AffectedCount.ShouldBe(3);
        result.Select(row => row.GetString(0)).ShouldBe(new[] { "a", "b", "c" });
        result.Select(row => row[2]).ShouldBe(new object?[] { 3m, 2m, 5m });
        result[1][1].ShouldBe((decimal)original.Version.Value);
        (await connection.GetAsync("items", "b", harness.Token)).ShouldBeNull();
        foreach (int index in new[] { 0, 2 })
        {
            var stored = (await connection.GetAsync("items", result[index].GetString(0)!, harness.Token)).ShouldNotBeNull();
            result[index][1].ShouldBe((decimal)stored.Version.Value);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - MERGE: a refused duplicate target preserves the earlier image and connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_DuplicateMergeTarget_ShouldReturnOneErrorAndRemainUsableAsync(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.CreateCollectionAsync("items", harness.Token);
        await connection.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a',{n:1})", cancellationToken: harness.Token);

        // Act
        var error = await Should.ThrowAsync<DocumentClientException>(async () => await connection.QueryAsync(
            "MERGE INTO items t USING ['a','a'] AS s ON KEY s WHEN MATCHED THEN DELETE RETURNING RAW t", cancellationToken: harness.Token));

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD01046");
        connection.IsOpen.ShouldBeTrue();
        (await connection.QueryAsync("SELECT RAW items.n FROM items", cancellationToken: harness.Token)).Documents.ShouldHaveSingleItem().GetInt32().ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - MERGE: EXPLAIN, RETURNING and affected counts cross both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_Merge_ShouldDescribeAndReturnUpdatedImageAsync(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.CreateCollectionAsync("items", harness.Token);
        await connection.QueryAsync("INSERT INTO items (KEY, VALUE) VALUES ('a',{n:1})", cancellationToken: harness.Token);
        foreach (var on in new[] { "KEY s.k", "META(t).id = s.k" })
        {
            string statement = "MERGE INTO items t USING [{k:'a',n:2}] AS s ON " + on + " WHEN MATCHED THEN UPDATE SET t.n = s.n RETURNING RAW t";
            // Act
            var plan = await connection.QueryAsync("EXPLAIN " + statement, cancellationToken: harness.Token);
            var updated = await connection.QueryAsync(statement, cancellationToken: harness.Token);
            // Assert
            plan.Documents.Select(row => row.GetProperty("operator").GetString()).ShouldBe(new[] {
                "Merge", on.StartsWith("KEY", System.StringComparison.Ordinal) ? "KeyLookup" : "KeyJoin", "MergeUpdate", "ReturningValue", "Select", "Project", "ExpressionSource" });
            updated.AffectedCount.ShouldBe(1);
            updated.Documents.ShouldHaveSingleItem().GetProperty("n").GetInt32().ShouldBe(2);
            connection.IsOpen.ShouldBeTrue();
        }
        (await connection.QueryAsync("SELECT RAW items.n FROM items", cancellationToken: harness.Token)).Documents.Single().GetInt32().ShouldBe(2);
    }
}
