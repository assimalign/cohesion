using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlCollectedInputTests : IDisposable
{
    private const long budget = 262144;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "collected-input-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Collected rows go to a file when a reservation needs their memory")]
    public async Task Yield_LargeReservation_ShouldMoveRestToFile()
    {
        // Arrange
        await using var engine = Create();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var source = Enumerable.Range(0, 1000).Select(i => new object?[] { i }).ToList();
        var input = Collect(source, DatabaseType.Int32, metrics, session);
        var reader = input.GetRowsAsync().GetAsyncEnumerator();
        var read = await ReadAsync(reader, 100);
        long held = metrics.PlainSelectMemoryBytes;

        // Act
        metrics.ReserveHashMemory(196608, budget);
        long left = metrics.PlainSelectMemoryBytes;
        long file = TempBytes(engine.TempSpace!);
        read.AddRange(await ReadAsync(reader));
        await reader.DisposeAsync();
        input.Dispose();

        // Assert
        held.ShouldBe(901 * SqlSelectMemory.VectorBytes([1]));
        left.ShouldBeInRange(StorageTempSpace.PageSize, 2 * StorageTempSpace.PageSize);
        file.ShouldBeGreaterThan(0);
        read.ShouldBe(Enumerable.Range(0, 1000).Select(i => (object?)i));
        metrics.HashMemoryBytes.ShouldBe(196608);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        metrics.Spill!.CollectedInput.ShouldBeNull();
        TempBytes(engine.TempSpace!).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Collected rows that take less than a file's reader stay in memory")]
    public async Task Yield_FewBytes_ShouldKeepRows()
    {
        // Arrange
        await using var engine = Create();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var source = Enumerable.Range(0, 100).Select(i => new object?[] { i }).ToList();
        var input = Collect(source, DatabaseType.Int32, metrics, session);
        var reader = input.GetRowsAsync().GetAsyncEnumerator();

        // Act
        var refusal = Should.Throw<SqlExecutionException>(() => metrics.ReserveHashMemory(budget - 5000, budget));
        long file = TempBytes(engine.TempSpace!);
        var read = await ReadAsync(reader);
        await reader.DisposeAsync();
        input.Dispose();

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe("CS05067");
        file.ShouldBe(0);
        read.ShouldBe(Enumerable.Range(0, 100).Select(i => (object?)i));
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Collected rows stay in their file when a second reservation is refused")]
    public async Task Yield_RowsInFile_ShouldKeepFile()
    {
        // Arrange
        await using var engine = Create();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var expected = Enumerable.Range(0, 16).Select(i => i + new string('x', 5000)).ToList();
        var input = Collect(expected.ConvertAll(text => new object?[] { text }), DatabaseType.String, metrics, session);
        var reader = input.GetRowsAsync().GetAsyncEnumerator();
        var read = await ReadAsync(reader, 1);
        metrics.ReserveHashMemory(120000, budget);
        long file = TempBytes(engine.TempSpace!);

        // Act
        var refusal = Should.Throw<SqlExecutionException>(() => metrics.ReserveHashMemory(100000, budget));
        long kept = TempBytes(engine.TempSpace!);
        read.AddRange(await ReadAsync(reader));
        await reader.DisposeAsync();
        input.Dispose();

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe("CS05067");
        file.ShouldBeGreaterThan(0);
        kept.ShouldBe(file);
        read.ShouldBe(expected);
        metrics.HashMemoryBytes.ShouldBe(120000);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Nothing reads on after collected rows were lost on their way to a file")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Yield_FailedMove_ShouldEndReading(bool cancel)
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        await using var engine = Create(fileQuota: 65536);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var source = Enumerable.Range(0, 800).Select(i => new object?[] { i + new string('x', 100) }).ToList();
        var input = Collect(source, DatabaseType.String, metrics, session, cancellation.Token);
        var reader = input.GetRowsAsync().GetAsyncEnumerator();
        await ReadAsync(reader, 1);
        if (cancel) { cancellation.Cancel(); }

        // Act
        var failure = Should.Throw<Exception>(() => metrics.ReserveHashMemory(100000, budget));
        var ended = await Record.ExceptionAsync(async () => await reader.MoveNextAsync());
        await reader.DisposeAsync();
        input.Dispose(failure);

        // Assert
        if (cancel) { failure.ShouldBeOfType<OperationCanceledException>(); }
        else { failure.ShouldBeOfType<SqlExecutionException>().Diagnostics[0].Code.ShouldBe("CS05067"); }
        ended.ShouldBeSameAs(failure);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
    }

    private SqlDatabaseEngine Create(long? fileQuota = null)
        => SqlDatabaseEngine.Create("collected",
            new() { TempDirectory = _root, StatementMemoryBudget = budget, StatementTempSpaceQuota = fileQuota });

    private static SqlCollectedInput Collect(List<object?[]> rows, DatabaseType type, SqlStatementMetrics metrics,
        SqlDatabaseSession session, CancellationToken cancellationToken = default)
    {
        var source = new SqlMaterializedResultSet([new DatabaseColumn { Name = "value", Ordinal = 0, Type = type }], rows);
        long bytes = source.ReserveMemory(metrics, budget, CancellationToken.None, plainSelect: true);
        return new(source, ref bytes, metrics, budget, session, cancellationToken);
    }

    private static async Task<List<object?>> ReadAsync(IAsyncEnumerator<DatabaseRow> reader, int count = int.MaxValue)
    {
        var values = new List<object?>();
        while (values.Count < count && await reader.MoveNextAsync()) { values.Add(reader.Current.GetValue(0)); }
        return values;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_bytes")]
    private static extern ref long TempBytes(StorageTempSpace space);
}
