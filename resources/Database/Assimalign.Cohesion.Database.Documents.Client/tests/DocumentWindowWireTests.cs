using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

public sealed class DocumentWindowWireTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Windows: complete partitions navigation diagnostics and EXPLAIN cross both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_Windows_ShouldPreserveWireContractAsync(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        // Act
        var rows = await connection.QueryAsync("SELECT ROW_NUMBER() OVER w AS n,RANK() OVER w AS rank,DENSE_RANK() OVER w AS dense,PERCENT_RANK() OVER w AS percent,CUME_DIST() OVER w AS cumulative,NTILE(8) OVER w AS bucket,LAG(x,0) OVER w AS previous,LEAD(x) OVER w AS next FROM [2,1,1] AS x WINDOW base AS (),w AS (base ORDER BY x) ORDER BY n LIMIT 1 OFFSET 1", cancellationToken: harness.Token);
        var unknown = await connection.QueryAsync("SELECT ROW_NUMBER() OVER (PARTITION BY x.p ORDER BY x.o) AS n FROM [{},{p:NULL},{p:NULL},{p:1},{p:1.0}] AS x ORDER BY n", cancellationToken: harness.Token);
        var plan = await connection.QueryAsync("EXPLAIN SELECT RANK() OVER () AS r FROM [1,2] AS x", cancellationToken: harness.Token);
        // Assert
        var row = rows.ShouldHaveSingleItem();
        row["n"].ShouldBe(2L); row["rank"].ShouldBe(1L); row["dense"].ShouldBe(1L);
        row["percent"].ShouldBe(0m); row["cumulative"].ShouldBe(2m / 3);
        row["bucket"].ShouldBe(2L); row["previous"].ShouldBe(1m); row["next"].ShouldBe(2m);
        rows.Columns.Select(c => c.Type).ShouldBe(new[] { DatabaseType.Int64, DatabaseType.Int64, DatabaseType.Int64, DatabaseType.Decimal, DatabaseType.Decimal, DatabaseType.Int64, DatabaseType.Decimal, DatabaseType.Decimal });
        unknown.Select(r => r["n"]).ShouldBe(new object?[] { 1L, 1L, 1L, 2L, 2L });
        plan.Documents.Count(d => d.GetProperty("operator").GetString() == "WindowAggregate").ShouldBe(1);
        var refusal = await Should.ThrowAsync<DocumentClientException>(async () => await connection.QueryAsync("SELECT NTILE(0) OVER () FROM [] AS x", cancellationToken: harness.Token));
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK00001");
        (await connection.QueryAsync("SELECT RAW ROW_NUMBER() OVER () FROM [1] AS x", cancellationToken: harness.Token)).Documents.ShouldHaveSingleItem().GetInt64().ShouldBe(1L);
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Frames: moving aggregates and IGNORE NULLS survive a located refusal on either transport")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_WindowFrames_ShouldPreserveValuesAndConnectionAsync(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        const string query = "SELECT SUM(x.v) OVER w AS total,NTH_VALUE(x.v,1) FROM LAST IGNORE NULLS OVER w AS tail " +
            "FROM [{id:1,v:4},{id:2},{id:3,v:7}] AS x WINDOW w AS (ORDER BY x.id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) ORDER BY x.id";

        // Act
        var failure = await Should.ThrowAsync<DocumentClientException>(async () => await connection.QueryAsync(
            "SELECT SUM(x) OVER (ROWS CURRENT ROW) FROM [] AS x", cancellationToken: harness.Token));
        var rows = await connection.QueryAsync(query, cancellationToken: harness.Token);

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD01048");
        diagnostic.Start.ShouldNotBeNull();
        rows.Select(row => (row["total"], row["tail"])).ShouldBe(new (object?, object?)[] { (4m, 4m), (4m, 4m), (7m, 7m) });
        rows.Columns.Select(column => column.Type).ShouldBe(new[] { DatabaseType.Decimal, DatabaseType.Decimal });
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - RANGE and GROUPS preserve values and connection reuse after a located arity error")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_RangeAndExcludedGroups_ShouldReuseConnectionAsync(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        const string invalid = "SELECT COUNT(*) OVER (ORDER BY x,x RANGE 1 PRECEDING) FROM [] AS x";

        // Act
        var failure = await Should.ThrowAsync<DocumentClientException>(async () =>
            await connection.QueryAsync(invalid, cancellationToken: harness.Token));
        var rows = await connection.QueryAsync("SELECT COUNT(*) OVER (ORDER BY x RANGE 1.5 PRECEDING) AS nearby," +
            "SUM(x) OVER (ORDER BY x GROUPS 1 PRECEDING EXCLUDE GROUP) AS previous FROM [1,2,2,4] AS x ORDER BY x",
            cancellationToken: harness.Token);

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD01054");
        diagnostic.Start.ShouldBe(invalid.IndexOf("RANGE", StringComparison.Ordinal));
        rows.Select(row => row["nearby"]).ShouldBe(new object?[] { 1L, 3L, 3L, 1L });
        rows.Select(row => row["previous"]).ShouldBe(new object?[] { null, 1m, 1m, 4m });
        rows.Columns.Select(column => column.Type).ShouldBe(new[] { DatabaseType.Int64, DatabaseType.Decimal });
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Windows: memory refusal is structured and a later query reuses the connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_WindowBudget_ShouldRefuseAndReuseAsync(bool tcp)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp, configureEngine: builder => builder.Options.StatementMemoryBudget = 8192);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        string values = string.Join(",", Enumerable.Range(0, 64));
        // Act
        var error = await Should.ThrowAsync<DocumentClientException>(async () => await connection.QueryAsync("SELECT ROW_NUMBER() OVER () AS n FROM [" + values + "] AS x LIMIT 1", cancellationToken: harness.Token));
        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        (await connection.QueryAsync("SELECT RAW 1 FROM [1] AS x", cancellationToken: harness.Token)).Documents.ShouldHaveSingleItem().GetDecimal().ShouldBe(1m);
    }
}
