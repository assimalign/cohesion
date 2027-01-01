using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlExecutionStackTests
{
    private const int kilobyte = 1024;
    // The smallest stack that .NET gives to a thread by itself: on Windows and macOS.
    private const int smallStack = 1536 * kilobyte;
    // The planner needs up to 15 KB of the caller's stack for each query of a list.
    private const int queries = 60;

    private const string join = "SELECT a.id FROM {0} a JOIN {0} b ON b.id=a.id";
    private const string derived = "SELECT id FROM (SELECT id FROM {0}) q";
    private const string window = "SELECT x.id FROM (SELECT a.id, ROW_NUMBER() OVER (ORDER BY a.id) AS n FROM {0} a JOIN {0} b ON b.id=a.id) x WHERE x.n>0";
    private const string union = "SELECT id FROM {0} WHERE id<5 UNION SELECT id FROM {0} WHERE id>3";
    private const string exists = "SELECT a.id FROM {0} a WHERE EXISTS (SELECT 1 FROM {0} b WHERE b.id=a.id)";

    [Theory(DisplayName = "Cohesion Test [Sql] - Stack: a reader moves on after 256 KB")]
    [InlineData(0, 200, true)]
    [InlineData(0, 300, false)]
    [InlineData(300, 200, true)]
    public void RefreshAsync_UsedStack_ShouldDecideWhetherToStay(int before, int used, bool stays)
    {
        // Arrange
        bool? stayed = null;
        var thread = new Thread(() => Use(before, () =>
        {
            SqlExecutionStack.RefreshAsync();
            Use(used, () => stayed = SqlExecutionStack.RefreshAsync().GetAwaiter().IsCompleted);
        }), smallStack);

        // Act
        thread.Start();
        thread.Join();

        // Assert
        stayed.ShouldBe(stays);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Stack: the first reader moves on when its caller has left too little")]
    public void RefreshAsync_LittleLeft_ShouldNotStay()
    {
        // Arrange
        bool? stayed = null;
        var thread = new Thread(() => UseMost(() => stayed = SqlExecutionStack.RefreshAsync().GetAwaiter().IsCompleted), smallStack);

        // Act
        thread.Start();
        thread.Join();

        // Assert
        stayed.ShouldBe(false);
    }

    // The function looks at the stack at the end of the list, where a chain is deepest, and at
    // each level of the way back.
    [Theory(DisplayName = "Cohesion Test [Sql] - Stack: a long WITH list needs half of a small stack at most", Timeout = 120_000)]
    [InlineData(join)]
    [InlineData(derived)]
    [InlineData(window)]
    [InlineData(union)]
    [InlineData(exists)]
    public async Task Execute_LongList_ShouldUseHalfOfASmallStack(string body)
    {
        // Arrange
        long most = 0;
        await using var engine = await BuildAsync(used => most = Math.Max(most, used));
        await using var session = await OpenAsync(engine);

        // Act
        var rows = await ReadAsync(session, List(body, queries) + $" SELECT id FROM c{queries} WHERE seen(id)>0 ORDER BY id");

        // Assert
        rows.ShouldBe(Enumerable.Range(1, 9));
        most.ShouldBeInRange(1, smallStack / 2);
    }

    // The caller's stack is large here. A chain that stays on it goes deeper than a small stack allows.
    [Theory(DisplayName = "Cohesion Test [Sql] - Stack: a long WITH list leaves a large stack as early as a small one", Timeout = 120_000)]
    [InlineData(join)]
    [InlineData(derived)]
    [InlineData(window)]
    [InlineData(union)]
    [InlineData(exists)]
    public async Task Execute_LargeStack_ShouldLeaveItEarly(string body)
    {
        // Arrange
        long most = 0;
        await using var engine = await BuildAsync(used => most = Math.Max(most, used));
        await using var session = await OpenAsync(engine);

        // Act
        var rows = await WithLargeStack(() => ReadAsync(session, List(body, 400) + " SELECT id FROM c400 ORDER BY id"));

        // Assert
        rows.ShouldBe(Enumerable.Range(1, 9));
        most.ShouldBeInRange(1, smallStack / 2);
    }

    // A query can nest 32 tables at most, and a list can have many such queries.
    [Theory(DisplayName = "Cohesion Test [Sql] - Stack: nested derived tables need half of a small stack at most", Timeout = 120_000)]
    [InlineData("SELECT q.id FROM ({0}) q", 28)]
    [InlineData("SELECT q.id FROM ({0}) q GROUP BY q.id", 28)]
    [InlineData("SELECT q.id FROM ({0}) q UNION ALL SELECT id FROM c0 WHERE id>100", 28)]
    [InlineData("SELECT x.id FROM (SELECT q.id, ROW_NUMBER() OVER (ORDER BY q.id) AS n FROM ({0}) q) x WHERE x.n>0", 14)]
    public async Task Execute_NestedTables_ShouldUseHalfOfASmallStack(string table, int levels)
    {
        // Arrange
        long most = 0;
        await using var engine = await BuildAsync(used => most = Math.Max(most, used));
        await using var session = await OpenAsync(engine);
        string query = "SELECT id FROM {0} WHERE seen(id)>0";
        for (int level = 0; level < levels; level++) { query = table.Replace("{0}", query, StringComparison.Ordinal); }

        // Act
        var rows = await ReadAsync(session, List(query, 3) + " SELECT id FROM c3 ORDER BY id");

        // Assert
        rows.ShouldBe(Enumerable.Range(1, 9));
        most.ShouldBeInRange(1, smallStack / 2);
    }

    // The list is longer than what the planner can walk on a small stack, so the caller has a large one.
    // The readers go on with the pool's stacks.
    [Theory(DisplayName = "Cohesion Test [Sql] - Stack: one early stop closes every reader of a long WITH list", Timeout = 120_000)]
    [InlineData(join)]
    [InlineData(derived)]
    [InlineData(window)]
    [InlineData(union)]
    [InlineData(exists)]
    public async Task Execute_EarlyStop_ShouldCloseEveryReader(string body)
    {
        // Arrange
        await using var engine = await BuildAsync(_ => { });
        await using var session = await OpenAsync(engine);
        string list = List(body, 400);

        // Act
        var first = await WithLargeStack(() => ReadAsync(session, list + " SELECT id FROM c400 LIMIT 1"));
        var any = await WithLargeStack(() => ReadAsync(session, list + " SELECT 7 WHERE EXISTS (SELECT 1 FROM c400)"));

        // Assert
        first.ShouldHaveSingleItem().ShouldBeInRange(1, 9);
        any.ShouldBe([7]);
    }

    private static string List(string body, int levels)
    {
        var sql = new StringBuilder("WITH RECURSIVE c0(id) AS (SELECT 1 UNION ALL SELECT id+1 FROM c0 WHERE id<9 AND seen(id)>0)");
        for (int level = 1; level <= levels; level++)
        { sql.Append($", c{level} AS (").AppendFormat(body, $"c{level - 1}").Append(')'); }
        return sql.ToString();
    }

    private static Task<List<int>> WithLargeStack(Func<Task<List<int>>> read)
    {
        var started = new TaskCompletionSource<Task<List<int>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            _ = SqlExecutionStack.Used; // The measure starts here.
            started.SetResult(read());
        }, 64 * kilobyte * kilobyte).Start();
        return started.Task.Unwrap();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Use(int kilobytes, Action then)
    {
        Span<byte> frame = stackalloc byte[kilobytes * kilobyte + 1];
        frame.Fill(1);
        then();
        frame[^1].ShouldBe((byte)1);
    }

    private static void UseMost(Action then)
    {
        if (RuntimeHelpers.TryEnsureSufficientExecutionStack()) { Use(16, () => UseMost(then)); }
        else { then(); }
    }

    private static async Task<SqlDatabaseEngine> BuildAsync(Action<long> seen)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("stack");
        builder.Functions.Add(SqlScalarFunction.Create("seen", (long id) => { seen(SqlExecutionStack.Used); return id; }));
        return await builder.BuildAsync(CancellationToken.None);
    }

    private static async Task<SqlDatabaseSession> OpenAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        return await database.CreateSessionAsync(CancellationToken.None);
    }

    private static async Task<List<int>> ReadAsync(SqlDatabaseSession session, string sql)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: timeout.Token);
        var rows = new List<int>();
        await foreach (var row in result.GetRowsAsync(timeout.Token)) { rows.Add(Convert.ToInt32(row.GetValue(0))); }
        return rows;
    }
}
