using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlPlanWalkTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "sql-plan-walk-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_temp)) { Directory.Delete(_temp, true); }
    }

    private const string join = "SELECT a.id FROM {0} a JOIN {0} b ON b.id=a.id";
    private const string window = "SELECT x.id FROM (SELECT a.id, ROW_NUMBER() OVER (ORDER BY a.id) AS n FROM {0} a JOIN {0} b ON b.id=a.id) x WHERE x.n>0";
    private const string plain = "WITH c0 AS (SELECT id FROM t WHERE id < 10)";
    private const string recursive = "WITH RECURSIVE c0(id) AS (SELECT 1 UNION ALL SELECT id+1 FROM c0 WHERE id<9)";

    private static string WithList(string start, string body, int levels)
    {
        var sql = new StringBuilder(start);
        for (int i = 1; i <= levels; i++)
        {
            sql.Append($", c{i} AS (").AppendFormat(body, $"c{i - 1}").Append(')');
        }
        return sql.ToString();
    }

    public static TheoryData<string> Bodies => new()
    {
        join,
        "SELECT a.id FROM {0} a, {0} b WHERE a.id=b.id",
        "SELECT id FROM {0} WHERE id<5 UNION SELECT id FROM {0} WHERE id>3",
        "SELECT id FROM {0} WHERE id<5 UNION ALL SELECT id FROM {0} WHERE id>=5",
        "SELECT id FROM {0} WHERE id IN (SELECT id FROM {0})",
        "SELECT a.id FROM {0} a WHERE EXISTS (SELECT 1 FROM {0} b WHERE b.id=a.id)",
        "SELECT a.id FROM (SELECT id FROM {0}) a JOIN (SELECT id FROM {0}) b ON b.id=a.id",
        join + " GROUP BY a.id",
        window,
        "SELECT a.id FROM {0} a LEFT JOIN {0} b ON b.id=a.id",
    };

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: repeated references preserve all nine rows", Timeout = 120_000)]
    [MemberData(nameof(Bodies))]
    public Task Execute_SharedInputs_ShouldReturnAllRows(string body) => CheckInputsAsync(body, 40);

    // The planner walks a list on its caller's stack and refuses one that does not fit.
    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: 60 shared levels fit a small execution stack", Timeout = 120_000)]
    [MemberData(nameof(Bodies))]
    public Task Execute_DeepList_ShouldFinish(string body) => CheckInputsAsync(body, 60);

    private async Task CheckInputsAsync(string body, int levels)
    {
        foreach (bool files in new[] { false, true })
        {
            var options = new SqlDatabaseEngineOptions();
            if (files) { options.TempDirectory = _temp; }
            await using var engine = SqlDatabaseEngine.Create("walk", options);
            await using var session = await OpenAsync(engine);
            foreach (string start in new[] { plain, recursive })
            {
                string query = WithList(start, body, levels) + $" SELECT id FROM c{levels} ORDER BY id";
                (await ReadAsync(session, query)).ShouldBe(Enumerable.Range(1, 9), query);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: shared write sources supply each row once", Timeout = 120_000)]
    [MemberData(nameof(Bodies))]
    public async Task Execute_WriteSources_ShouldApplyAllRows(string body)
    {
        await using var engine = SqlDatabaseEngine.Create("walk-writes", new() { TempDirectory = _temp });
        await using var session = await OpenAsync(engine);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await session.ExecuteAsync("CREATE TABLE target(id INT, v INT)", cancellationToken: token);
        foreach (string start in new[] { plain, recursive })
        {
            string list = WithList(start, body, 40);
            await session.ExecuteAsync(list + " INSERT INTO target SELECT id,0 FROM c40", cancellationToken: token);
            (await ReadAsync(session, "SELECT id FROM target ORDER BY id")).ShouldBe(Enumerable.Range(1, 9));
            await session.ExecuteAsync(list + " UPDATE target SET v=c40.id FROM c40 WHERE target.id=c40.id", cancellationToken: token);
            (await ReadAsync(session, "SELECT v FROM target ORDER BY id")).ShouldBe(Enumerable.Range(1, 9));
            await session.ExecuteAsync(list + " DELETE FROM target USING c40 WHERE target.v=c40.id", cancellationToken: token);
            (await ReadAsync(session, "SELECT id FROM target")).ShouldBeEmpty();
            string name = start == plain ? "copied" : "recursive_copy";
            await session.ExecuteAsync($"CREATE TABLE {name} AS " + list + " SELECT id FROM c40", cancellationToken: token);
            (await ReadAsync(session, $"SELECT id FROM {name} ORDER BY id")).ShouldBe(Enumerable.Range(1, 9));
        }

        // MERGE accepts only a non-recursive WITH list.
        await session.ExecuteAsync(WithList(plain, body, 40) + " MERGE INTO target USING c40 ON target.id=c40.id " +
            "WHEN NOT MATCHED THEN INSERT VALUES (c40.id,0)", cancellationToken: token);
        (await ReadAsync(session, "SELECT id FROM target ORDER BY id")).ShouldBe(Enumerable.Range(1, 9));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: two readers share a view after definition changes", Timeout = 120_000)]
    [MemberData(nameof(Bodies))]
    public async Task Execute_SharedView_ShouldReadEachCatalogImage(string body)
    {
        await CheckViewAsync(plain, body);
        await CheckViewAsync("WITH RECURSIVE c0(id) AS (SELECT CAST(id AS BIGINT) FROM t WHERE id=1 " +
            "UNION ALL SELECT id+1 FROM c0 WHERE id<9)", body);
    }

    private async Task CheckViewAsync(string start, string body)
    {
        var storage = new TestObjects.CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("walk-view", new() { StorageStrategy = storage }))
        {
            await using var writer = await OpenAsync(engine);
            await writer.ExecuteAsync("CREATE FUNCTION step(x INT) RETURNS INT IMMUTABLE RETURN x");
            await writer.ExecuteAsync("CREATE VIEW v AS " + WithList(start, body, 40) +
                " SELECT step(CAST(id AS INT)) AS id FROM c40");
        }
        await using var reopened = SqlDatabaseEngine.Create("walk-view", new()
        {
            StorageStrategy = storage.CaptureDurableImages(),
            TempDirectory = _temp,
        });
        var database = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var first = await database.CreateSessionAsync(CancellationToken.None);
        await using var second = await database.CreateSessionAsync(CancellationToken.None);

        await ReadTogetherAsync(1);
        await first.ExecuteAsync("CREATE OR REPLACE FUNCTION step(x INT) RETURNS INT IMMUTABLE RETURN x+1");
        await ReadTogetherAsync(2);
        await first.ExecuteAsync("CREATE DOMAIN positive AS INT CHECK (VALUE>0)");
        await ReadTogetherAsync(2);
        await first.ExecuteAsync("ALTER TABLE t ADD COLUMN extra INT DEFAULT 7");
        await ReadTogetherAsync(2);

        async Task ReadTogetherAsync(int firstValue)
        {
            // Hold the first reader just after binding until both have the same view body.
            using var readers = new Barrier(2);
            SqlPlan? shared = null;
            SqlQueryExecutor.AfterPlan = (_, plan) =>
            {
                var query = ((SqlJoinPlan)plan).Bindings[0].Source.Derived!.Query;
                var previous = Interlocked.CompareExchange(ref shared, query, null);
                readers.SignalAndWait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
                if (previous is not null) { query.ShouldBeSameAs(previous); }
            };
            try
            {
                const string sql = "SELECT id FROM v ORDER BY id";
                var results = await Task.WhenAll(Task.Run(() => ReadAsync(first, sql)), Task.Run(() => ReadAsync(second, sql)));
                shared.ShouldNotBeNull();
                foreach (var rows in results) { rows.ShouldBe(Enumerable.Range(firstValue, 9)); }
            }
            finally { SqlQueryExecutor.AfterPlan = null; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: each check visits each shared query once")]
    [InlineData(8, false)]
    [InlineData(40, false)]
    [InlineData(8, true)]
    [InlineData(40, true)]
    public async Task Walk_SharedInputs_ShouldVisitEachPlanOnce(int levels, bool fromInput)
    {
        await using var engine = SqlDatabaseEngine.Create("count-walk", new());
        await using var session = await OpenAsync(engine);
        var executor = Executor(session.Database);
        int visits = 0;
        var plan = CountedList(session.Database, levels, () =>
        {
            if (++visits > levels + 2) { throw new InvalidOperationException("Repeated a shared query."); }
        });
        var root = fromInput ? plan.Input : plan;

        executor.PlanUsesJson(root, CancellationToken.None).ShouldBeFalse();
        visits.ShouldBe(levels + 1);
        executor.PlanUsesJson(plan, CancellationToken.None).ShouldBeFalse();
        visits.ShouldBe(levels + 2);
        visits = 0;
        SqlPlanExecutor.HasOperatorSpillCorrelation(root).ShouldBeFalse();
        visits.ShouldBe(levels + 1);
        SqlPlanExecutor.HasOperatorSpillCorrelation(plan).ShouldBeFalse();
        visits.ShouldBe(levels + 2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - WITH: cancellation interrupts a walk before the next definition")]
    public async Task Walk_CancelDuringList_ShouldStopWithoutCachingTheRest()
    {
        await using var engine = SqlDatabaseEngine.Create("cancel-walk", new());
        await using var session = await OpenAsync(engine);
        var executor = Executor(session.Database);
        using var cancellation = new CancellationTokenSource();
        int visits = 0;
        var plan = CountedList(session.Database, 400, () => { if (++visits == 20) { cancellation.Cancel(); } });

        Should.Throw<OperationCanceledException>(() => executor.PlanUsesJson(plan, cancellation.Token));
        visits.ShouldBe(20);
        plan.Relations[^1].NeedsNoExpressionScope.ShouldBeFalse();
        executor.PlanUsesJson(plan, CancellationToken.None).ShouldBeFalse();
        plan.Relations[^1].NeedsNoExpressionScope.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: an unbound read cannot establish a reusable answer")]
    [InlineData("SELECT id FROM t")]
    [InlineData("SELECT a.id FROM t a JOIN t b ON a.id=b.id")]
    [InlineData("SELECT (SELECT MAX(id) FROM t) AS id")]
    [InlineData("SELECT d.id FROM (SELECT id FROM t ORDER BY id LIMIT 5) AS d")]
    [InlineData("SELECT id FROM paired")]
    public async Task Walk_UnboundTable_ShouldRecheckItsAncestors(string source)
    {
        await using var engine = SqlDatabaseEngine.Create("unbound-walk", new());
        await using var session = await OpenAsync(engine);
        await session.ExecuteAsync("CREATE VIEW paired AS WITH n AS (SELECT id FROM t) SELECT a.id FROM n a JOIN n b ON a.id=b.id");
        var database = session.Database;
        var definitions = new SqlBoundTableCache(database.Catalog);
        var executor = Executor(database, definitions);
        var plan = (SqlWithPlan)Plan(database, WithList($"WITH c0 AS ({source})", join, 40) + " SELECT id FROM c40");
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        executor.PlanUsesJson(plan, timeout.Token).ShouldBeFalse();
        definitions.IsBound(table).ShouldBeFalse();
        plan.Relations.ShouldAllBe(r => !r.NeedsNoExpressionScope);
        definitions.Get(table, timeout.Token);
        executor.PlanUsesJson(plan, timeout.Token).ShouldBeFalse();
        plan.Relations.ShouldAllBe(r => r.NeedsNoExpressionScope);
    }

    // A schema change by another session can leave a prepared plan with a cache that has not bound
    // its table yet. LIMIT 0 never opens the table, so every definition stays without an answer.
    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: a table that is never read adds one check for each level", Timeout = 120_000)]
    [InlineData("SELECT id FROM t LIMIT 0")]
    [InlineData("SELECT id FROM t WHERE 1=0")]
    public async Task Execute_TableThatIsNeverRead_ShouldFinish(string source)
    {
        await using var engine = SqlDatabaseEngine.Create("unread-walk", new());
        await using var session = await OpenAsync(engine);
        var database = session.Database;
        var definitions = new SqlBoundTableCache(database.Catalog);
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        var plan = Plan(database, WithList($"WITH c0 AS ({source})", join, 40) + " SELECT id FROM c40");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, timeout.Token);
        try
        {
            var context = new SqlStatementContext(transaction, database.Coordinator);

            await using var result = (DatabaseResultSet)await Executor(database, definitions).ExecuteAsync(plan, context, timeout.Token);
            int rows = 0;
            await foreach (var row in result.GetRowsAsync(timeout.Token)) { rows++; }

            rows.ShouldBe(0);
            definitions.IsBound(table).ShouldBeFalse();
        }
        finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }
    }

    // A level that hands back a row can run its reader on its own stack. The way back changes to a
    // fresh stack too when this one is deep, so 300 levels need no more of it than 40.
    [Fact(DisplayName = "Cohesion Test [Sql] - WITH: rows on their way back do not stack every level", Timeout = 120_000)]
    public async Task Execute_RowsOnTheirWayBack_ShouldUseFreshStacks()
    {
        int deepest = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("walk-stack");
        builder.Functions.Add(SqlScalarFunction.Create("seen", (long id) =>
        {
            deepest = Math.Max(deepest, new StackTrace(fNeedFileInfo: false).FrameCount);
            return id;
        }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await OpenAsync(engine);
        string start = recursive.Replace("id<9", "id<3", StringComparison.Ordinal);
        const string body = join + " WHERE seen(a.id)>0";

        (await ReadAsync(session, WithList(start, body, 40) + " SELECT id FROM c40 ORDER BY id")).ShouldBe([1, 2, 3]);
        int few = deepest;
        deepest = 0;
        (await ReadAsync(session, WithList(start, body, 300) + " SELECT id FROM c300 ORDER BY id")).ShouldBe([1, 2, 3]);

        deepest.ShouldBeLessThan(3 * few);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - WITH: a LATERAL input keeps the operators around it out of files")]
    public async Task Walk_LateralInput_ShouldReportItsCorrelation()
    {
        await using var engine = SqlDatabaseEngine.Create("lateral-walk", new());
        await using var session = await OpenAsync(engine);
        var plan = (SqlWithPlan)Plan(session.Database, "WITH c AS (SELECT a.id FROM t a JOIN LATERAL " +
            "(SELECT b.id FROM t b WHERE b.id<a.id ORDER BY b.id LIMIT 1) x ON TRUE) SELECT id FROM c");

        for (int pass = 0; pass < 2; pass++) { SqlPlanExecutor.HasOperatorSpillCorrelation(plan).ShouldBeTrue(); }

        plan.Relations[0].HasNoSpillCorrelation.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - WITH: positive answers stay independent on a second walk")]
    public async Task Walk_OnePositiveAnswer_ShouldNeverReuseTheOtherAnswer()
    {
        await using var engine = SqlDatabaseEngine.Create("positive-walk", new());
        await using var session = await OpenAsync(engine);
        var database = session.Database;
        var executor = Executor(database);
        var scoped = (SqlWithPlan)Plan(database, "WITH c AS (SELECT ARRAY[id] AS xs FROM t) SELECT xs FROM c");
        var correlated = (SqlWithPlan)Plan(database,
            "WITH c AS (SELECT a.id FROM t a WHERE EXISTS (SELECT 1 FROM t b WHERE a.id=b.id)) SELECT id FROM c");

        SqlPlanExecutor.HasOperatorSpillCorrelation(scoped).ShouldBeFalse();
        executor.PlanUsesJson(correlated, CancellationToken.None).ShouldBeFalse();
        for (int pass = 0; pass < 2; pass++)
        {
            executor.PlanUsesJson(scoped.Input, CancellationToken.None).ShouldBeTrue();
            SqlPlanExecutor.HasOperatorSpillCorrelation(correlated.Input).ShouldBeTrue();
        }
        scoped.Relations[0].NeedsNoExpressionScope.ShouldBeFalse();
        correlated.Relations[0].HasNoSpillCorrelation.ShouldBeFalse();
    }

    // Each plan is a join. Count its first binding, whether accessed by index or by enumeration,
    // so neither walk needs a counter or a test callback in the engine.
    private static SqlWithPlan CountedList(SqlDatabase database, int levels, Action visit)
    {
        var template = (SqlJoinPlan)Plan(database, string.Format(join, "t"));
        var relations = new List<SqlDerivedRelation>();
        var query = template with { Bindings = new CountingBindings(template.Bindings, visit) };
        for (int i = 0; i < levels; i++)
        {
            var relation = new SqlDerivedRelation($"c{i}", query, template.Columns) { IsCommonTable = true };
            relations.Add(relation);
            var bindings = template.Bindings.Select(b => b with { Source = new SqlRelationSource(relation) }).ToArray();
            query = template with { Bindings = new CountingBindings(bindings, visit) };
        }
        return new SqlWithPlan(query, relations);
    }

    private sealed class CountingBindings : IReadOnlyList<SqlRelationBinding>
    {
        private readonly IReadOnlyList<SqlRelationBinding> _items;
        private readonly Action _visit;

        public CountingBindings(IReadOnlyList<SqlRelationBinding> items, Action visit)
        {
            _items = items;
            _visit = visit;
        }

        public int Count => _items.Count;
        public SqlRelationBinding this[int index]
        {
            get
            {
                if (index == 0) { _visit(); }
                return _items[index];
            }
        }

        public IEnumerator<SqlRelationBinding> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) { yield return this[i]; }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static SqlPlan Plan(SqlDatabase database, string sql)
        => new SqlPlanner(database.Catalog, null, database.Definitions.Functions)
            .Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression);

    private static SqlPlanExecutor Executor(SqlDatabase database, SqlBoundTableCache? definitions = null)
        => new(database.DataStorage, database.Catalog, database.IndexManager, definitions ?? database.Definitions);

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: a single expression opens the statement scope")]
    [InlineData("JSON_EXISTS(CAST(id AS TEXT), '$')")]
    [InlineData("ARRAY[id] IS NOT NULL")]
    [InlineData("CAST(id AS TEXT) ~ '[0-9]'")]
    [InlineData("ARRAY(SELECT 1) IS NOT NULL")]
    public async Task Execute_OneScopedExpression_ShouldOpenTheOuterScope(string expression)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("walk-scope");
        builder.Options.TempDirectory = _temp;
        builder.Functions.Add(SqlScalarFunction.Create<int, bool>("in_scope",
            static _ => SqlJsonPathExecution.Current is not null, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await OpenAsync(engine);
        string[] queries =
        [
            $"WITH a AS (SELECT 1 AS n), b AS (SELECT id FROM t WHERE {expression}) " +
                "SELECT in_scope(0) FROM a CROSS JOIN b",
            $"WITH a AS (SELECT 1 AS n WHERE EXISTS (SELECT id FROM t WHERE {expression})) SELECT in_scope(0) FROM a",
            $"WITH a AS (SELECT d.id FROM (SELECT id FROM t WHERE {expression}) d) SELECT in_scope(0) FROM a",
            $"WITH RECURSIVE a(id) AS (SELECT 1 UNION ALL SELECT id+1 FROM a WHERE id<2 AND {expression}) " +
                "SELECT in_scope(0) FROM a",
        ];
        foreach (string query in queries)
        {
            await CheckScopeAsync(query);
            // Some syntax sets a shortcut on the root. Exercise the bound walk on its own too.
            SqlQueryExecutor.AfterPlan = (_, plan) => plan.ContainsJsonPath = false;
            try { await CheckScopeAsync(query); }
            finally { SqlQueryExecutor.AfterPlan = null; }
        }

        async Task CheckScopeAsync(string sql)
        {
            var rows = await SqlPredicateExecutionTests.RowsAsync(session, sql);
            rows.ShouldNotBeEmpty(sql);
            rows.ShouldAllBe(row => Equals(row[0], true), sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - WITH: an old row reads a frozen default without opening a scope")]
    public async Task Execute_FrozenDefault_ShouldReadTheLiteral()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("walk-default");
        builder.Functions.Add(SqlScalarFunction.Create<int, bool>("in_scope",
            static _ => SqlJsonPathExecution.Current is not null, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await OpenAsync(engine);
        await session.ExecuteAsync("ALTER TABLE t ADD COLUMN v INT DEFAULT JSON_VALUE('7', '$' RETURNING INT)");

        var rows = await SqlPredicateExecutionTests.RowsAsync(session,
            "WITH a AS (SELECT v FROM t) SELECT v,in_scope(0) FROM a");
        rows.Count.ShouldBe(10);
        rows.ShouldAllBe(row => Equals(row[0], 7) && Equals(row[1], false));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH: a shared query can spool its set or loop to files")]
    [InlineData("SELECT id FROM t UNION SELECT id FROM t", "set-operation")]
    [InlineData("SELECT u.id FROM u JOIN t ON u.id>t.id+9998", "join-inner")]
    public async Task Execute_OperatorUnderSharedInputs_ShouldUseFiles(string source, string stage)
    {
        await using var engine = SqlDatabaseEngine.Create("walk-spill", new()
        {
            TempDirectory = _temp,
            StatementMemoryBudget = 262_144,
        });
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT)");
        await session.ExecuteAsync("INSERT INTO t SELECT n FROM GENERATE_SERIES(1,10000) AS s(n)");
        await session.ExecuteAsync("CREATE TABLE u(id INT)");
        await session.ExecuteAsync("INSERT INTO u VALUES (10000)");
        string start = $"WITH c0 AS (SELECT MIN(id) AS id FROM ({source}) d)";
        string query = WithList(start, join, 10) + " SELECT id FROM c10";
        bool spilled = false;
        SqlRowCollector.ObserveSpill = phase => spilled |= phase == stage;
        try
        {
            (await ReadAsync(session, query)).ShouldHaveSingleItem().ShouldBe(stage == "join-inner" ? 10000 : 1);
            spilled.ShouldBeTrue();
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        }
        finally { SqlRowCollector.ObserveSpill = null; }
    }

    private static async Task<SqlDatabaseSession> OpenAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t SELECT n FROM GENERATE_SERIES(1,10) AS s(n)", cancellationToken: CancellationToken.None);
        return session;
    }

    private static async Task<List<int>> ReadAsync(SqlDatabaseSession session, string sql)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var rows = new List<int>();
        await foreach (var row in result.GetRowsAsync(token)) { rows.Add(Convert.ToInt32(row.GetValue(0))); }
        return rows;
    }
}
