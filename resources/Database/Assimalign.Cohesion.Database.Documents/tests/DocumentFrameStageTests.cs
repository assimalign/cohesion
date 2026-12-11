using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentFrameStageTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: DISTINCT ordering compares effective bounds and value modifiers")]
    [InlineData("SUM(x) OVER (ORDER BY x RANGE 1.5 PRECEDING EXCLUDE NO OTHERS)", "SUM(x) OVER (ORDER BY x RANGE 1.50 PRECEDING)", true)]
    [InlineData("SUM(x) OVER (ORDER BY x RANGE 1.5 PRECEDING)", "SUM(x) OVER (ORDER BY x RANGE 1.6 PRECEDING)", false)]
    [InlineData("SUM(x) OVER (ORDER BY x GROUPS 1 PRECEDING EXCLUDE GROUP)", "SUM(x) OVER (ORDER BY x GROUPS 1 PRECEDING EXCLUDE TIES)", false)]
    [InlineData("SUM(x) OVER (ORDER BY x)", "SUM(x) OVER (ORDER BY x RANGE UNBOUNDED PRECEDING)", true)]
    [InlineData("SUM(x) OVER (ORDER BY x ROWS CURRENT ROW)", "SUM(x) OVER (ORDER BY x ROWS UNBOUNDED PRECEDING)", false)]
    [InlineData("NTH_VALUE(x,1) OVER (ORDER BY x)", "NTH_VALUE(x,1) FROM FIRST RESPECT NULLS OVER (ORDER BY x)", true)]
    [InlineData("NTH_VALUE(x,1) OVER (ORDER BY x)", "NTH_VALUE(x,1) FROM LAST OVER (ORDER BY x)", false)]
    [InlineData("FIRST_VALUE(x) OVER (ORDER BY x)", "FIRST_VALUE(x) IGNORE NULLS OVER (ORDER BY x)", false)]
    public async Task Execute_DistinctWindowOrdering_ShouldCompareEffectiveFramesAndModifiersAsync(string projection, string order, bool equivalent)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("frame-equivalence", new());
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        string query = $"SELECT DISTINCT {projection} AS v FROM [1,2] AS x ORDER BY {order}";

        // Act / Assert
        if (equivalent)
        {
            var rows = await DocumentSubqueryTests.RowsAsync(session, query);
            rows.ShouldNotBeEmpty();
        }
        else
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD01014");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: grouped subqueries run before DISTINCT final ordering and limit")]
    public async Task Execute_GroupedAndNestedFrames_ShouldPreserveStageOrderAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("grouped-frames", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);

        // Act / Assert
        var grouped = await DocumentSubqueryTests.RowsAsync(session, "SELECT q.n AS v FROM (SELECT SUM(COUNT(*)) OVER " +
            "(ORDER BY x ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS n FROM [3,3,3,1,1,2] AS x GROUP BY x) AS q ORDER BY q.n DESC LIMIT 2");
        grouped.Select(row => row.GetValue(0)).ShouldBe(new object?[] { 4m, 3m });
        var distinct = await DocumentSubqueryTests.RowsAsync(session, "SELECT DISTINCT SUM(x) OVER (ORDER BY x) AS v " +
            "FROM [2,1,1,3] AS x ORDER BY v DESC LIMIT 1 OFFSET 1");
        distinct.ShouldHaveSingleItem().GetValue(0).ShouldBe(4m);
        var aliases = await DocumentSubqueryTests.RowsAsync(session, "SELECT SUM(x) OVER (ORDER BY x ROWS CURRENT ROW) AS a," +
            "SUM(x) OVER (ORDER BY x ROWS UNBOUNDED PRECEDING) AS b FROM [3,1,2] AS x ORDER BY b DESC");
        aliases.Select(row => (row.GetValue(0), row.GetValue(1))).ShouldBe(new (object?, object?)[] { (3m,6m), (2m,3m), (1m,1m) });
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: a named excluded frame runs over grouped subquery rows before DISTINCT and LIMIT")]
    public async Task Execute_NamedExcludedFrame_ShouldFoldGroupsBeforeFinalPagingAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("grouped-exclusion", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT DISTINCT q.n AS n FROM (SELECT SUM(COUNT(*)) OVER w AS n " +
            "FROM [1,1,2,3,3,3,4] AS x GROUP BY x WINDOW w AS " +
            "(ORDER BY x GROUPS BETWEEN 1 PRECEDING AND 1 FOLLOWING EXCLUDE CURRENT ROW)) AS q ORDER BY n DESC LIMIT 2";

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, query);

        // Assert
        rows.Select(row => row.GetValue(0)).ShouldBe(new object?[] { 5m, 3m });
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: multiple inherited RANGE offset keys refuse at the frame")]
    [InlineData("SELECT SUM(x) OVER (w RANGE 1.5 PRECEDING EXCLUDE TIES) FROM [] AS x WINDOW w AS (ORDER BY x,x+1)")]
    [InlineData("EXPLAIN SELECT SUM(x) OVER f FROM [] AS x WINDOW w AS (ORDER BY x,x+1), f AS (w RANGE 1.5 PRECEDING EXCLUDE TIES)")]
    public async Task Execute_InheritedRangeOrderArity_ShouldLocateOffsetFrameAsync(string query)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("frame-arity", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        const string frame = "RANGE 1.5 PRECEDING EXCLUDE TIES";

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));

        // Assert
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        int start = query.IndexOf(frame, System.StringComparison.Ordinal);
        diagnostic.Code.ShouldBe("CD01054");
        diagnostic.Message.ShouldBe("A RANGE offset frame requires exactly one ORDER BY term.");
        diagnostic.Start.ShouldBe(start);
        diagnostic.End.ShouldBe(start + frame.Length);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: decimal distance boundaries cannot overflow or round across a key")]
    [InlineData("ASC")]
    [InlineData("DESC")]
    public async Task Execute_ExtremeRangeKeys_ShouldKeepExactBoundariesAsync(string direction)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("range-exactness", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        const string keys = "[-79228162514264337593543950335,-79228162514264337593543950334," +
            "79228162514264337593543950334,79228162514264337593543950335]";
        string query = $"SELECT COUNT(*) OVER (ORDER BY x {direction} RANGE BETWEEN 0.5 PRECEDING AND 0.5 FOLLOWING) AS n," +
            $"COUNT(*) OVER (ORDER BY x {direction} RANGE BETWEEN 79228162514264337593543950335 PRECEDING " +
            $"AND 79228162514264337593543950335 FOLLOWING) AS p FROM {keys} AS x";

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, query);

        // Assert
        rows.Count.ShouldBe(4);
        rows.ShouldAllBe(row => row.GetInt64(0) == 1 && row.GetInt64(1) == 2);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: cancellation and callback failure release excluded group state")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_InterruptedExcludedFrame_ShouldReleaseAllReservationsAsync(bool cancel)
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        int added = 0, finished = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("excluded-unwind");
        builder.Functions.Add(DocumentAggregateFunction.Create<int, decimal, decimal>("fragile_group", () => 0,
            (n, _) => ++added == 2 ? throw new System.InvalidOperationException("callback failed") : n + 1,
            n => { finished++; return n; }));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        string call = cancel ? "MIN(x)" : "fragile_group(x)";
        var request = DocumentQueryRequest.FromOql($"SELECT {call} OVER (ORDER BY x GROUPS BETWEEN 1 PRECEDING AND 1 FOLLOWING " +
            "EXCLUDE TIES) AS n FROM [1,2,3,4] AS x");
        var observed = new HashSet<DocumentWindowCharge>();
        db.SkipWindowCharge = charge =>
        {
            observed.Add(charge);
            // The first result has live deque candidates and their payload reservations.
            if (cancel && charge == DocumentWindowCharge.Result) { cancellation.Cancel(); }
            return false;
        };

        // Act
        try
        {
            DocumentAggregateMemory? statement = null;
            await db.RunAsync(session, async operation =>
            {
                var memory = operation.GetStatementMemory(cancellation.Token);
                statement = memory;
                async Task Execute() => await DocumentPlanExecutor.ExecuteAsync(db, operation, request.Statement, null, cancellation.Token);
                if (cancel) { await Should.ThrowAsync<System.OperationCanceledException>(Execute); }
                else
                {
                    var error = await Should.ThrowAsync<DatabaseException>(Execute);
                    error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05017");
                }
                memory.Bytes.ShouldBe(0L);
                return true;
            }, CancellationToken.None);

            // Assert
            statement.ShouldNotBeNull().WindowRestartVisits.ShouldBe(0);
            observed.ShouldContain(DocumentWindowCharge.PeerIndex);
            observed.ShouldContain(DocumentWindowCharge.ExclusionIntervals);
            if (cancel)
            {
                observed.ShouldContain(DocumentWindowCharge.Transition);
                observed.ShouldContain(DocumentWindowCharge.MovingInputs);
                observed.ShouldContain(DocumentWindowCharge.MovingState);
                observed.ShouldContain(DocumentWindowCharge.MovingQueue);
            }
            else
            {
                observed.ShouldContain(DocumentWindowCharge.RestartVisit);
                added.ShouldBe(2);
                finished.ShouldBe(0);
            }
        }
        finally { db.SkipWindowCharge = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: RATIO uses the whole partition without a frame and skips nonnumbers")]
    public async Task Execute_RatioDefaults_ShouldUseNumericPartitionTotalAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ratio-default", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT RATIO_TO_REPORT(x.v) OVER (ORDER BY x.id) AS ratio " +
            "FROM [{id:0,v:2},{id:1,v:6},{id:2},{id:3,v:NULL},{id:4,v:'a'}] AS x ORDER BY x.id");
        var zeros = await DocumentSubqueryTests.RowsAsync(session, "SELECT RATIO_TO_REPORT(x) OVER () AS ratio FROM [0,-3,3] AS x");
        const string mixedFrame = " OVER () AS v FROM [7,'x'] AS x";
        var mixed = await DocumentSubqueryTests.RowsAsync(session, "SELECT RATIO_TO_REPORT(x)" + mixedFrame);
        var sumError = await Should.ThrowAsync<DatabaseException>(() =>
            DocumentSubqueryTests.RowsAsync(session, "SELECT SUM(x)" + mixedFrame));

        // Assert
        rows.Select(row => row.GetValue(0)).ShouldBe(new object?[] { 0.25m, 0.75m, null, null, null });
        zeros.ShouldAllBe(row => row.IsNull(0));
        mixed.Select(row => row.GetValue(0)).ShouldBe(new object?[] { 1m, null });
        sumError.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02008");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: RESPECT NULLS maps a missing frame value to NULL and preserves a missing navigation target")]
    public async Task Execute_RespectNullsWithMissingTarget_ShouldDistinguishFrameValuesFromNavigationAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("frame-missing", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT FIRST_VALUE(r.v) RESPECT NULLS OVER f AS first_v, " +
            "LAST_VALUE(r.v) RESPECT NULLS OVER f AS last_v, NTH_VALUE(r.v,1) RESPECT NULLS OVER f AS nth_v, " +
            "LAG(r.v) RESPECT NULLS OVER w AS lag_v, LEAD(r.v) RESPECT NULLS OVER w AS lead_v " +
            "FROM [{k:1,v:7},{k:2},{k:3,v:8}] AS r WINDOW w AS (ORDER BY r.k), f AS (w ROWS CURRENT ROW) ORDER BY r.k";

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, query);

        // Assert
        rows.Count.ShouldBe(3);
        for (int column = 0; column < 3; column++)
        {
            rows[1].IsNull(column).ShouldBeTrue();
            rows[1].IsMissing(column).ShouldBeFalse();
        }
        rows[0].IsMissing(4).ShouldBeTrue();
        rows[2].IsMissing(3).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: eager planning reports a located condition on empty input")]
    [InlineData("SUM(x) OVER (ORDER BY x ROWS BETWEEN CURRENT ROW AND 1 PRECEDING)", "CD01047")]
    [InlineData("SUM(x) OVER (ORDER BY x ROWS BETWEEN UNBOUNDED FOLLOWING AND UNBOUNDED FOLLOWING)", "CD01047")]
    [InlineData("SUM(x) OVER (ORDER BY x ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED PRECEDING)", "CD01047")]
    [InlineData("SUM(x) OVER (ROWS CURRENT ROW)", "CD01048")]
    [InlineData("NTILE(2) OVER (ORDER BY x ROWS CURRENT ROW)", "CD01049")]
    [InlineData("LEAD(x) OVER (ORDER BY x ROWS CURRENT ROW)", "CD01049")]
    [InlineData("LAST_VALUE(x) FROM FIRST OVER (ORDER BY x)", "CD01050")]
    [InlineData("SUM(x) IGNORE NULLS OVER (ORDER BY x)", "CD01051")]
    [InlineData("LOWER(x) OVER ()", "CD01052")]
    [InlineData("app_scalar(x) OVER ()", "CD01052")]
    [InlineData("SUM(x) OVER (ORDER BY x ROWS $n PRECEDING)", "CK00001")]
    [InlineData("SUM(x) OVER (ORDER BY x ROWS -2 PRECEDING)", "CK00001")]
    [InlineData("NTH_VALUE(x,0) OVER (ORDER BY x)", "CK00001")]
    [InlineData("NTH_VALUE(x,$n) OVER (ORDER BY x)", "CK00001")]
    public async Task Execute_InvalidFrame_ShouldRefuseBeforeReadingInputAsync(string expression, string code)
    {
        // Arrange
        var builder = DocumentDatabaseEngine.CreateBuilder("frame-refusal");
        builder.Functions.Add(DocumentScalarFunction.Create<string, string>("app_scalar", value => value));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "SELECT " + expression + " AS n FROM [] AS x", new Dictionary<string, object?> { ["n"] = 1L }, CancellationToken.None));

        // Assert
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        int start = diagnostic.Start.ShouldNotBeNull();
        start.ShouldBeGreaterThanOrEqualTo(7);
        diagnostic.End.ShouldNotBeNull().ShouldBeGreaterThan(start);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: function and modifier errors identify the offending text")]
    [InlineData("SELECT nosuch(x) FROM [] AS x", "nosuch", "CD00008", "Unknown OQL function 'nosuch'.", false)]
    [InlineData("SELECT nosuch(x) OVER () FROM [] AS x", "nosuch", "CD00008", "Unknown OQL function 'nosuch'.", false)]
    [InlineData("EXPLAIN SELECT \"No\"\"Such\" (x) OVER () FROM [] AS x", "\"No\"\"Such\"", "CD00008", "Unknown OQL function 'No\"Such'.", false)]
    [InlineData("SELECT nosuch(x) IGNORE NULLS OVER () AS v FROM @rows AS x", "nosuch", "CD00008", "Unknown OQL function 'nosuch'.", false)]
    [InlineData("SELECT nosuch(x) IGNORE NULLS OVER () AS v FROM @rows AS x", "nosuch", "CD00008", "Unknown OQL function 'nosuch'.", true)]
    [InlineData("SELECT nosuch(x) FROM FIRST OVER () AS v FROM @rows AS x", "nosuch", "CD00008", "Unknown OQL function 'nosuch'.", false)]
    [InlineData("SELECT nosuch(x) FROM FIRST OVER () AS v FROM @rows AS x", "nosuch", "CD00008", "Unknown OQL function 'nosuch'.", true)]
    [InlineData("SELECT LAST_VALEU(x) IGNORE NULLS OVER (ORDER BY x) AS v FROM @rows AS x", "LAST_VALEU", "CD00008", "Unknown OQL function 'LAST_VALEU'.", false)]
    [InlineData("SELECT LAST_VALEU(x) IGNORE NULLS OVER (ORDER BY x) AS v FROM @rows AS x", "LAST_VALEU", "CD00008", "Unknown OQL function 'LAST_VALEU'.", true)]
    [InlineData("SELECT app_agg(x) IGNORE NULLS OVER () AS v FROM @rows AS x", "IGNORE NULLS", "CD01051", "This function does not accept RESPECT NULLS or IGNORE NULLS.", true)]
    [InlineData("SELECT app_agg(x) FROM FIRST OVER () AS v FROM @rows AS x", "FROM FIRST", "CD01050", "FROM FIRST or FROM LAST requires NTH_VALUE.", true)]
    [InlineData("SELECT app_scalar(x) IGNORE NULLS OVER () AS v FROM @rows AS x", "app_scalar(x)", "CD01052", "OVER requires an aggregate or window function.", true)]
    [InlineData("SELECT nosuch(x) IGNORE NULLS FROM @rows AS x", "IGNORE NULLS", "CD01051", "This function does not accept RESPECT NULLS or IGNORE NULLS.", false)]
    [InlineData("SELECT nosuch(x) FROM FIRST RESPECT NULLS FROM @rows AS x", "FROM FIRST", "CD01050", "FROM FIRST or FROM LAST requires NTH_VALUE.", false)]
    public async Task Execute_InvalidFunctionOrModifier_ShouldLocateDiagnosticAsync(string text, string token, string code, string message, bool registerFunctions)
    {
        // Arrange
        var builder = DocumentDatabaseEngine.CreateBuilder("frame-unknown");
        if (registerFunctions)
        {
            builder.Functions.Add(DocumentAggregateFunction.Create<decimal, decimal, decimal>("app_agg", () => 0m, (sum, x) => sum + x, sum => sum));
            builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("app_scalar", x => x));
        }
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        int start = text.IndexOf(token, System.StringComparison.Ordinal);
        using var rows = JsonDocument.Parse("[]");
        var parameters = new Dictionary<string, object?> { ["rows"] = rows.RootElement };
        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(text, parameters, CancellationToken.None));
        // Assert
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message.ShouldBe(message);
        diagnostic.Start.ShouldBe(start);
        diagnostic.End.ShouldBe(start + token.Length);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: a framed named window executes directly and refuses either copy")]
    [InlineData("SELECT SUM(x) OVER (base) FROM [] AS x WINDOW base AS (ORDER BY x RANGE 1.5 PRECEDING)")]
    [InlineData("SELECT SUM(x) OVER w FROM [] AS x WINDOW base AS (ORDER BY x GROUPS CURRENT ROW EXCLUDE TIES), w AS (base)")]
    [InlineData("SELECT SUM(x) OVER (base) FROM [] AS x WINDOW base AS (ORDER BY x ROWS CURRENT ROW)")]
    [InlineData("SELECT SUM(x) OVER w FROM [] AS x WINDOW base AS (ORDER BY x ROWS CURRENT ROW), w AS (base)")]
    public async Task Execute_FramedWindowCopy_ShouldRefuseEagerlyAsync(string query)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("frame-copy", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));

        // Assert
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD01053");
        int start = diagnostic.Start.ShouldNotBeNull();
        diagnostic.End.ShouldNotBeNull().ShouldBeGreaterThan(start);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: bounds change computed cells while equivalent keys share evaluation")]
    public async Task Execute_DifferentFrames_ShouldEvaluateSortKeyOncePerInputAsync()
    {
        // Arrange
        int keys = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("frame-sharing");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("count_key", x => { keys++; return x; }));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT SUM(x) OVER (ORDER BY count_key(x) ROWS CURRENT ROW) AS a," +
            "SUM(x) OVER (ORDER BY count_key(x) ROWS UNBOUNDED PRECEDING) AS b FROM [2,1,3] AS x ORDER BY b");

        // Assert
        keys.ShouldBe(3);
        rows.Select(row => (row.GetValue(0), row.GetValue(1))).ShouldBe(new (object?, object?)[] { (1m, 1m), (2m, 3m), (3m, 6m) });
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: NTH defaults and oversized indices preserve empty result semantics")]
    public async Task Execute_NthDefaultsAndOversize_ShouldReadFromFirstOrReturnNullAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("frame-nth", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT NTH_VALUE(x.v,2) OVER (ORDER BY x.id) AS defaulted," +
            "NTH_VALUE(x.v,9223372036854775807) FROM LAST IGNORE NULLS OVER (ORDER BY x.id) AS outside " +
            "FROM [{id:1},{id:2,v:9},{id:3,v:3}] AS x ORDER BY x.id");

        // Assert
        rows.Select(row => row.GetValue(0)).ShouldBe(new object?[] { null, 9m, 9m });
        rows.ShouldAllBe(row => row.IsNull(1));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: EXPLAIN spells each explicit and defaulted frame in a shared sort")]
    public async Task Explain_EquivalentOrderWithDifferentFrames_ShouldDescribeBothWithoutCallingFunctionsAsync()
    {
        // Arrange
        int visited = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("frame-explain");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("observe_key", x => { visited++; return x; }));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await session.CreateCollectionAsync("items", CancellationToken.None);

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, "EXPLAIN SELECT SUM(v) OVER (ORDER BY observe_key(v) ROWS CURRENT ROW) AS singleton," +
            "SUM(v) OVER (ORDER BY observe_key(v)) AS running,RATIO_TO_REPORT(v) OVER (ORDER BY observe_key(v)) AS ratio," +
            "MIN(v) OVER (ORDER BY observe_key(v) RANGE 1.5 PRECEDING EXCLUDE NO OTHERS) AS low," +
            "MAX(v) OVER (ORDER BY observe_key(v) GROUPS BETWEEN 1 PRECEDING AND CURRENT ROW EXCLUDE TIES) AS high FROM items");

        // Assert
        var detail = rows.Single(row => row.GetString(2) == "WindowAggregate").GetString(5)!;
        detail.ShouldContain("sort_groups=1", Case.Sensitive);
        detail.ShouldContain("ROWS CURRENT ROW", Case.Sensitive);
        detail.ShouldContain("RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW", Case.Sensitive);
        detail.ShouldContain("UNBOUNDED FOLLOWING", Case.Sensitive);
        detail.ShouldContain("[frame=RANGE 1.5 PRECEDING EXCLUDE NO OTHERS]", Case.Sensitive);
        detail.ShouldContain("[frame=GROUPS BETWEEN 1 PRECEDING AND CURRENT ROW EXCLUDE TIES]", Case.Sensitive);
        visited.ShouldBe(0);
        session.LastQueryDocumentsRead.ShouldBe(0);
    }
}
