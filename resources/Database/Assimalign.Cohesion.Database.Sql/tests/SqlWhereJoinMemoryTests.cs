using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Runs joins whose conditions stand in WHERE with little statement memory. The search knows how many rows a table has, not how long their
/// texts are, so a table can also turn out to be too large while the join runs.
/// </summary>
public sealed class SqlWhereJoinMemoryTests
{
    /// <summary>
    /// Joins the same tables with much and with little memory. What the join keeps has to fit in half of it, the other half is for the result.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: the order and the methods follow the memory of the statement")]
    [InlineData(300000, "SELECT COUNT(*), SUM(b.id) FROM mark a, mark b, mark c WHERE c.v = b.id AND b.k = a.k", "b scan, c hash, a hash", "385,4410")]
    [InlineData(70000, "SELECT COUNT(*), SUM(b.id) FROM mark a, mark b, mark c WHERE c.v = b.id AND b.k = a.k", "c scan, b by key, a hash", "385,4410")]
    [InlineData(300000, "SELECT COUNT(*), SUM(b.id) FROM note a, note b WHERE b.id = a.id AND b.id > 13", "a scan, b hash", "57,2394")]
    [InlineData(15000, "SELECT COUNT(*), SUM(b.id) FROM note a, note b WHERE b.id = a.id AND b.id > 13", "b scan, a by key", "57,2394")]
    [InlineData(300000, "SELECT COUNT(*), SUM(kind.id) FROM mark a, kind, mark c WHERE kind.id = a.k AND c.v = kind.v",
        "c scan, kind hash, a hash", "274,2852")]
    [InlineData(45000, "SELECT COUNT(*), SUM(kind.id) FROM mark a, kind, mark c WHERE kind.id = a.k AND c.v = kind.v",
        "c scan, kind hash, a hash", "274,2852")]
    [InlineData(300000, "SELECT COUNT(*), SUM(note.id) FROM note, mark b, mark c WHERE c.k = note.id AND b.k = note.id",
        "b scan, note hash, c hash", "336,9930")]
    [InlineData(60000, "SELECT COUNT(*), SUM(note.id) FROM note, mark b, mark c WHERE c.k = note.id AND b.k = note.id",
        "b scan, note by key, c hash", "336,9930")]
    [InlineData(300000, "SELECT COUNT(*), SUM(note.id) FROM note, mark, part WHERE note.id = mark.id AND part.note = note.id AND part.nr = 2",
        "part scan, note by key, mark by key", "70,2485")]
    [InlineData(12000, "SELECT COUNT(*), SUM(note.id) FROM note, mark, part WHERE note.id = mark.id AND part.note = note.id AND part.nr = 2",
        "part scan, note by key, mark by key", "70,2485")]
    [InlineData(500000, "SELECT COUNT(*), SUM(a.id) FROM big a, big b WHERE a.x = b.id", "a scan, b hash", "1200,720600")]
    [InlineData(300000, "SELECT COUNT(*), SUM(a.id) FROM big a, big b WHERE a.x = b.id", "a scan, b by key", "1200,720600")]
    [InlineData(12000, "SELECT COUNT(*), SUM(a.id) FROM big a, big b WHERE a.x = b.id", "a scan, b by key", "1200,720600")]
    public Task Execute_LittleMemory_ShouldChooseWhatFits(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, false, sql, plan, expected);

    /// <summary>
    /// Keeps two tables that do not fit in half of the memory together. No index leads to one of them.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: an order that needs more than half of the memory still runs when none needs less")]
    [InlineData(75000, "SELECT COUNT(*), SUM(a.id) FROM mark a, mark c, mark b WHERE a.k = b.k AND b.v = c.v", "a scan, b hash, c hash", "1920,135360")]
    [InlineData(45000, "SELECT COUNT(*), SUM(a.id) FROM mark a, mark b, note WHERE a.k = b.k AND note.id = b.v", "b scan, note hash (unused), a hash (unused) >> mark scan, mark hash, note by key", "328,23140")]
    [InlineData(33000, "SELECT COUNT(*), SUM(a.id) FROM mark a, mark b, note WHERE a.k = b.k AND note.id = b.v", "b scan, note by key, a hash", "328,23140")]
    public Task Execute_NothingFitsInHalf_ShouldChooseForTheWholeMemory(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, false, sql, plan, expected);

    /// <summary>
    /// Keeps a table that needs more memory than its number of rows tells. No row has left the join yet, so the join starts again in its written order.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a hash that does not fit gives way to the written order")]
    [InlineData(60000, "SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE note.k = mark.k",
        "mark scan, note hash (unused) >> note scan, mark loop", "164,5837")]
    [InlineData(60000, "SELECT note.id, mark.id FROM note, mark WHERE note.k = mark.k AND note.id + mark.id < 25 ORDER BY 1, 2",
        "mark scan, note hash (unused) >> note scan, mark loop", "1,17;4,8;8,6;19,3;23,1")]
    [InlineData(40000, "SELECT COUNT(*), SUM(b.id) FROM note a, note b WHERE b.id = a.id AND b.id > 13",
        "a scan, b hash (unused) >> note scan, note by key", "57,2394")]
    [InlineData(95000, "SELECT COUNT(*), SUM(note.id) FROM note, mark b, mark c WHERE c.k = note.id AND b.k = note.id",
        "b scan, note hash, c hash (unused) >> mark scan, note by key, mark hash", "336,9930")]
    [InlineData(50000, "SELECT COUNT(*), SUM(part.note) FROM mark, note, part WHERE note.id = mark.id AND part.nr = mark.v AND " +
        "note.k >= part.v", "part scan, note loop, mark by key >> note scan, mark by key, part hash (unused)", "378,17200")]
    [InlineData(50000, "SELECT COUNT(*), SUM(a.id) FROM mark a, mark c, mark b WHERE a.k = b.k AND b.v = c.v",
        "a scan, b hash, c hash (unused) >> mark scan, mark loop, mark hash (unused)", "1920,135360")]
    [InlineData(90000, "SELECT COUNT(*), SUM(a.id) FROM mark a, mark b, note WHERE a.k = b.k AND note.id = b.v",
        "b scan, note hash, a hash (unused) >> mark scan, mark hash, note by key", "328,23140")]
    public Task Execute_HashThatDoesNotFit_ShouldRunTheWrittenOrder(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, false, sql, plan, expected);

    /// <summary>
    /// Has further conditions beside the equality. The found order checks them at its steps, and the written order has to check each of them too.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: the written order checks the conditions that had moved to other steps")]
    [InlineData(60000, "SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE note.k = mark.k AND 100 / (note.k + 1) > 9",
        "mark scan, note hash (unused) >> note scan, mark loop", "31,1079")]
    [InlineData(60000, "SELECT COUNT(*), SUM(note.id) FROM note, mark, kind WHERE note.k = mark.k AND mark.v = kind.v AND 100 / " +
        "(note.k + 1) > 9", "mark scan, kind hash, note hash (unused) >> note scan, mark loop, kind hash", "24,736")]
    [InlineData(60000, "SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE note.k = mark.k AND note.id > mark.v",
        "mark scan, note hash (unused) >> note scan, mark loop", "138,5596")]
    [InlineData(60000, "SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE note.k = mark.k AND note.id + mark.id > 100",
        "mark scan, note hash (unused) >> note scan, mark loop", "89,3642")]
    [InlineData(60000, "SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE note.k = mark.k AND note.body LIKE 'n%' AND mark.v > 3",
        "mark scan, note hash (unused) >> note scan, mark loop", "137,4956")]
    public Task Execute_WrittenOrderAfterAll_ShouldCheckEveryCondition(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, false, sql, plan, expected);

    /// <summary>
    /// Reads the tables in their written order from the start. A table that does not fit as a hash fits as a list of rows, and then every pair is compared.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a written join without a second order reads its hash as a loop")]
    [InlineData(25400, "SELECT COUNT(*), SUM(kind.id) FROM note LEFT JOIN kind ON kind.id = note.k, mark WHERE note.k = mark.k",
        "mark scan, note hash (unused), kind hash (unused) >> note scan, kind by key, mark hash (unused)", "164,709")]
    [InlineData(22000, "SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE COALESCE(note.k, 0) = mark.k AND mark.v < 20",
        "note scan, mark hash (unused)", "136,4743")]
    [InlineData(25400, "SELECT COUNT(*), SUM(kind.id) FROM mark a, kind, mark c WHERE kind.id = a.k AND c.v = kind.v",
        "c scan, kind hash, a hash (unused) >> mark scan, kind by key, mark hash (unused)", "274,2852")]
    [InlineData(25400, "SELECT COUNT(*), SUM(mark.id) FROM part LEFT JOIN kind ON kind.id = part.nr, note, mark WHERE part.note = " +
        "note.id AND note.id BETWEEN 3 AND 9 AND mark.k = part.v", "mark scan, note loop by key, part by key, kind hash", "50,3581")]
    public Task Execute_WrittenHashThatDoesNotFit_ShouldCompareThePairs(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, false, sql, plan, expected);

    /// <summary>
    /// Joins a table through WHERE to an outer join, which keeps its written order. No hash fits, neither in the memory nor in parts from a file.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="pairs">The number of pairs that loops compare at both steps.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: an outer join that WHERE joins to a table reads its hashes as loops")]
    [InlineData("SELECT COUNT(*), SUM(w.id) FROM mark m, wide w RIGHT JOIN wide v ON v.k = w.k WHERE w.id = m.id", 412000, "640,44720")]
    [InlineData("SELECT COUNT(*), SUM(a.id) FROM kind m, big a RIGHT JOIN big b ON b.x = a.x WHERE a.v = m.id", 1464000, "960,574080")]
    public Task Execute_OuterJoinWhoseHashesDoNotFit_ShouldCompareThePairs(string sql, long pairs, string expected)
        => RunAsync(262144, hasFiles: true, async session =>
        {
            // Arrange
            session.Database.Catalog.ReadAllColumnsForTest = false;

            // Act
            string rows = await RowsAsync(session, sql);
            long compared = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;

            // Assert
            rows.ShouldBe(expected, sql);
            compared.ShouldBeGreaterThanOrEqualTo(pairs, sql);
        });

    /// <summary>
    /// Keeps rows with a long text, far more than fit. The engine has a folder for temporary files, so the join goes on with the hash in a file.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a hash that does not fit goes to a temporary file")]
    [InlineData(300000, "SELECT COUNT(*), SUM(a.id) FROM wide a, wide b WHERE a.k = b.k", "a scan, b hash (file)", "1800,360900")]
    [InlineData(300000, "SELECT COUNT(*), SUM(a.id) FROM wide a, wide b, wide c WHERE a.k = b.k AND c.id = b.id",
        "b scan, c hash (file), a hash (file)", "1800,360900")]
    [InlineData(300000, "SELECT COUNT(*), SUM(part.nr) FROM part, wide, note WHERE wide.k = part.v AND note.id = part.note AND note.k > 40",
        "note scan, part by key, wide hash (file)", "174,348")]
    [InlineData(300000, "SELECT COUNT(*), SUM(wide.id) FROM part, wide, kind WHERE wide.k = part.v AND kind.id = part.nr",
        "part scan, kind hash, wide hash (file)", "1202,238958")]
    [InlineData(300000, "SELECT COUNT(*), SUM(mark.id) FROM mark LEFT JOIN kind ON kind.id = mark.k, wide WHERE wide.k = mark.k AND mark.v > 5",
        "mark scan, kind hash, wide hash (file)", "469,33685")]
    [InlineData(300000, "SELECT a.id, b.id FROM wide a, wide b WHERE a.k = b.k AND a.id + 350 < b.id ORDER BY 1, 2 LIMIT 3",
        "a scan, b hash (file)", "1,361;2,362;3,363")]
    public Task Execute_TemporaryFiles_ShouldWriteTheHashThatDoesNotFit(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, true, sql, plan, expected);

    /// <summary>
    /// Joins one table by an index and keeps another one that does not fit. The conditions stand in ON, in WHERE or in both.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a hash beside an index step can go to a file too")]
    [InlineData(300000, "SELECT COUNT(*), SUM(note.k) FROM part LEFT JOIN wide ON wide.k = part.v JOIN note ON note.id = part.note",
        "part scan, note hash, wide hash (file)", "939,23266")]
    [InlineData(300000, "SELECT COUNT(*), SUM(note.k) FROM part JOIN note ON note.id = part.note LEFT JOIN wide ON wide.k = part.v",
        "part scan, note hash, wide hash (file)", "939,23266")]
    [InlineData(300000, "SELECT COUNT(*), SUM(wide.id) FROM part CROSS JOIN kind JOIN wide ON wide.k = part.v AND kind.id = part.nr",
        "part scan, kind hash, wide hash (file)", "1202,238958")]
    [InlineData(300000, "SELECT COUNT(*), SUM(note.k) FROM part JOIN note ON note.id = part.note, wide WHERE wide.k = part.v",
        "part scan, note hash, wide hash (file)", "939,23266")]
    public Task Execute_IndexStepBesideAHash_ShouldStillWriteTheHash(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, true, sql, plan, expected);

    /// <summary>
    /// Joins two tables of which one fits in the memory but not in half of it. In these places a join can write its hash to a file, so it needs no reserve.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a join counts on temporary files where it has them")]
    [InlineData(300000, "SELECT COUNT(*), SUM(q.v) FROM (SELECT a.v FROM big a, big b WHERE a.x = b.id) q", "a scan, b hash", "1200,14400")]
    [InlineData(300000, "WITH q AS (SELECT a.v FROM big a, big b WHERE a.x = b.id) SELECT COUNT(*), SUM(v) FROM q", "a scan, b hash", "1200,14400")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind WHERE id IN (SELECT a.id FROM big a, big b WHERE a.x = b.id)", "a scan, b hash", "20,210")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind WHERE id IN (SELECT a.id FROM big a, big b WHERE a.x = b.id AND a.v + kind.id > 20)",
        "a scan, b hash", "10,155")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind WHERE 1000 < (SELECT COUNT(*) FROM big a, big b WHERE a.x = b.id)", "a scan, b hash", "20,210")]
    [InlineData(300000, "SELECT COUNT(*) FROM big a, big b WHERE a.x = b.id UNION ALL SELECT id FROM kind WHERE id < 3", "a scan, b hash", "1200;1;2")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind z WHERE EXISTS (SELECT 1 FROM kind y WHERE y.id = z.id) AND id IN (SELECT " +
        "a.id FROM big a, big b WHERE a.x = b.id)", "a scan, b hash", "20,210")]
    [InlineData(300000, "SELECT v.n FROM (VALUES ((SELECT COUNT(*) FROM big a, big b WHERE a.x = b.id))) AS v(n)", "a scan, b hash", "1200")]
    [InlineData(300000, "SELECT COUNT(*), SUM(g.n) FROM kind, GENERATE_SERIES(1, (SELECT COUNT(*) FROM big a, big b WHERE a.x = b.id " +
        "AND a.v + kind.id = 9)) AS g(n)", "bound: kind scan, g for each row + a scan, b hash", "432,10584")]
    [InlineData(300000, "SELECT COUNT(*), SUM(r) FROM (SELECT ROW_NUMBER() OVER (ORDER BY a.id) AS r FROM big a, big b WHERE a.x = " +
        "b.id AND a.v + b.v = 9) q", "a scan, b hash", "48,1176")]
    public Task Execute_PlaceWithTemporaryFiles_ShouldKeepTheWholeTable(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, true, sql, plan, expected);

    /// <summary>
    /// Joins the same tables where a join keeps its rows in memory although the engine has temporary files. With less than 256 KB no statement has any.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a join does not count on temporary files where it has none")]
    [InlineData(300000, "SELECT COUNT(*) FROM (SELECT DISTINCT a.v FROM big a, big b WHERE a.x = b.id) q", "a scan, b by key", "25")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind WHERE EXISTS (SELECT 1 FROM big a, big b WHERE a.x = b.id AND a.v + b.v > 40)",
        "a scan, b by key", "20,210")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind WHERE EXISTS (SELECT 1 FROM big a, big b WHERE a.x = b.id AND a.v + kind.id > 30)",
        "a scan, b by key", "14,189")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind WHERE id < 4 AND 1100 < (SELECT COUNT(*) FROM big a, big b WHERE a.x = " +
        "b.id AND a.v + kind.id > 3)", "a scan, b by key", "2,5")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind WHERE id < 4 AND 1100 < (SELECT COUNT(*) FROM (SELECT a.v FROM big a, big " +
        "b WHERE a.x = b.id) q WHERE q.v + kind.id > 3)", "a scan, b by key", "2,5")]
    [InlineData(300000, "SELECT COUNT(*), SUM(id) FROM kind WHERE id = (SELECT a.v FROM big a, big b WHERE a.x = b.id AND a.id + b.id = 41)",
        "a scan, b by key", "1,5")]
    [InlineData(300000, "SELECT a.v, COUNT(*) FROM big a, big b WHERE a.x = b.id AND a.v + b.v < 9 GROUP BY ROLLUP (a.v) ORDER BY 1 NULLS LAST",
        "a scan, b by key", "0,48;4,48;7,48;NULL,144")]
    [InlineData(300000, "SELECT CARDINALITY(ARRAY(SELECT a.id FROM big a, big b WHERE a.x = b.id AND a.v + b.v = 9))", "a scan, b by key", "48")]
    [InlineData(300000, "SELECT CARDINALITY(ARRAY(SELECT COUNT(*) FROM big a, big b WHERE a.x = b.id GROUP BY a.v))", "a scan, b by key", "25")]
    [InlineData(300000, "SELECT COUNT(*), SUM(a.id) FROM big a, big b WHERE a.x = b.id AND a.v + b.v = 9 AND EXISTS (SELECT 1 FROM " +
        "kind WHERE kind.id = a.v)", "a scan, b by key", "48,28248")]
    [InlineData(300000, "SELECT COUNT(*) FILTER (WHERE a.v < (SELECT MAX(id) FROM kind)) FROM big a, big b WHERE a.x = b.id AND a.v + b.v = 9",
        "a scan, b by key", "48")]
    [InlineData(262143, "SELECT COUNT(*), SUM(a.id) FROM big a, big b WHERE a.x = b.id", "a scan, b by key", "1200,720600")]
    public Task Execute_PlaceWithoutTemporaryFiles_ShouldKeepWhatFits(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, true, sql, plan, expected);

    /// <summary>
    /// Joins two tables once for each row of another one. The hash does not fit in any of the runs.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a join that runs for each enclosing row starts again in each run")]
    [InlineData(60000, "SELECT COUNT(*), SUM(kind.id) FROM kind WHERE 5 < (SELECT COUNT(*) FROM note, mark WHERE note.k = mark.k AND " +
        "mark.v = kind.id)", "mark by value, note hash (unused) >> 20 runs: note scan, mark loop by value", "18,172")]
    [InlineData(60000, "SELECT kind.id, (SELECT SUM(note.id) FROM note, mark WHERE note.k = mark.k AND mark.v = kind.id) FROM kind " +
        "WHERE kind.id < 4 ORDER BY 1", "mark by value, note hash (unused) >> 3 runs: note scan, mark loop by value", "1,206;2,217;3,263")]
    public Task Execute_JoinForEachEnclosingRow_ShouldStartAgainInEachRun(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, false, sql, plan, expected);

    /// <summary>
    /// Joins two tables, and the enclosing row gives a key of one or of both. A whole table does not fit in the memory, the rows of a key do.
    /// </summary>
    /// <param name="memory">The memory of a statement in bytes.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a join keeps only the rows with the keys of the enclosing row")]
    [InlineData(40000, "SELECT SUM(n) FROM (SELECT (SELECT COUNT(*) FROM note a, mark b WHERE a.k = b.v AND a.k = o.id) AS n FROM kind o) q",
        "b scan, a hash by value", "161")]
    [InlineData(40000, "SELECT SUM(n) FROM (SELECT (SELECT COUNT(*) FROM note a, kind b WHERE a.k = b.v AND b.id < o.v AND a.k = " +
        "o.id AND b.id = o.v) AS n FROM kind o) q", "b by key, a loop by value", "0")]
    [InlineData(40000, "SELECT SUM(n) FROM (SELECT (SELECT COUNT(*) FROM mark a, part b WHERE a.k = b.v AND a.k = o.v AND b.v = " +
        "o.id) AS n FROM kind o) q", "a by value, b hash by value", "45")]
    [InlineData(40000, "SELECT SUM(n) FROM (SELECT (SELECT COUNT(*) FROM part a, mark b WHERE a.note <= o.v AND a.nr = b.k AND b.id " +
        "= o.id AND a.nr = o.v) AS n FROM kind o) q", "b by key, a loop by value", "1")]
    public Task Execute_JoinForEachEnclosingRow_ShouldKeepTheRowsOfItsKeys(int memory, string sql, string plan, string expected)
        => CheckAsync(memory, false, sql, plan, expected);

    /// <summary>
    /// Reads the order that took the place of the first one from the output of EXPLAIN ANALYZE.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - WHERE join memory: EXPLAIN ANALYZE shows the written order below the join")]
    public async Task ExplainAnalyze_HashThatDoesNotFit_ShouldShowTheWrittenOrder()
    {
        // Arrange
        await using var engine = await CreateAsync(60000, null);
        await using var session = await SeedAsync(engine);

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "EXPLAIN ANALYZE SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE note.k = mark.k");
        var lines = new List<string>();
        await foreach (var row in result.GetRowsAsync())
        {
            if (row.GetValue(2) is "TableScan" or "JoinStep" or "WrittenOrder")
            { lines.Add($"{row.GetValue(0)} {row.GetValue(1)} {row.GetValue(2)} {row.GetValue(3)}: {row.GetValue(5)}: {row.GetValue(7)}"); }
        }

        // Assert
        lines.ShouldBe([
            "2 1 TableScan dbo.mark: estimate_kind=exact_probe; probe_entries=140; probe_pages=1: 141",
            "3 1 JoinStep dbo.note: Inner; HashJoin; estimate_kind=heuristic; hash_budget=no_spill; hash_status=not_used: ",
            "4 3 TableScan dbo.note: estimate_kind=exact_probe; probe_entries=70; probe_pages=1: 122",
            "5 1 WrittenOrder : runs=1; reason=memory: ",
            "6 5 TableScan dbo.note: estimate_kind=exact_probe; probe_entries=70; probe_pages=1: 122",
            "7 5 JoinStep dbo.mark: Inner; NestedLoop; estimate_kind=heuristic; hash_budget=no_spill: 9800",
            "8 7 TableScan dbo.mark: estimate_kind=exact_probe; probe_entries=140; probe_pages=1: 141",
        ]);
    }

    /// <summary>
    /// Runs the kept plan of a join whose hash does not fit. The written order takes its place in each run, with the values of that run.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a kept plan runs the written order in each run")]
    public async Task Execute_KeptPlanThatDoesNotFit_ShouldRunTheWrittenOrderEachTime()
    {
        // Arrange
        await using var engine = await CreateAsync(60000, null);
        await using var session = await SeedAsync(engine);
        var runs = new List<string>();

        // Act
        for (int value = 1; value < 4; value++)
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                "SELECT @p AS p, note.id, mark.id FROM note, mark WHERE note.k = mark.k", new Dictionary<string, object?> { ["p"] = value });
            long count = 0, sum = 0;
            await foreach (var row in result.GetRowsAsync())
            { (count, sum) = (count + 1, sum + Convert.ToInt64(row.GetValue(0), CultureInfo.InvariantCulture)); }
            runs.Add($"{count} rows, {sum}, {session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs} pairs");
        }

        // Assert
        runs.ShouldBe(["164 rows, 164, 9800 pairs", "164 rows, 328, 9800 pairs", "164 rows, 492, 9800 pairs"]);
    }

    /// <summary>
    /// Refuses a join of which not even the rows of one table fit. The statement after it has the whole memory again.
    /// </summary>
    /// <param name="sql">The join.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a join that fits in no order is refused")]
    [InlineData("SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE note.k = mark.k")]
    [InlineData("SELECT COUNT(*), SUM(b.id) FROM mark a, mark b, mark c WHERE c.v = b.id AND b.k = a.k")]
    public async Task Execute_NoOrderFits_ShouldRefuseTheStatement(string sql)
    {
        // Arrange
        await using var engine = await CreateAsync(20000, null);
        await using var session = await SeedAsync(engine);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql));
        string rows = await RowsAsync(session, "SELECT COUNT(*), SUM(note.id) FROM note, mark WHERE note.id = mark.id");

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05067");
        rows.ShouldBe("70,2485");
    }

    /// <summary>
    /// Writes what a join finds. In 60,000 bytes its hash does not fit, so every pair is compared, and each row is written once.
    /// </summary>
    /// <param name="memory">The statement memory in bytes.</param>
    /// <param name="sql">The writing statement.</param>
    /// <param name="query">A query for what it has written.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the join compares.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a writing statement writes each row once")]
    [InlineData(60000, "INSERT INTO kind SELECT note.id * 1000 + mark.id, note.k FROM note, mark WHERE note.k = mark.k",
        "SELECT COUNT(*), SUM(id), SUM(v) FROM kind", "184,5848859,4099", 9800)]
    [InlineData(200000, "INSERT INTO kind SELECT note.id * 1000 + mark.id, note.k FROM note, mark WHERE note.k = mark.k",
        "SELECT COUNT(*), SUM(id), SUM(v) FROM kind", "184,5848859,4099", 164)]
    [InlineData(60000, "CREATE TABLE made AS SELECT note.id AS n, mark.id AS m FROM note, mark WHERE note.k = mark.k",
        "SELECT COUNT(*), SUM(n), SUM(m) FROM made", "164,5837,11649", 9800)]
    [InlineData(200000, "CREATE TABLE made AS SELECT note.id AS n, mark.id AS m FROM note, mark WHERE note.k = mark.k",
        "SELECT COUNT(*), SUM(n), SUM(m) FROM made", "164,5837,11649", 164)]
    [InlineData(200000, "UPDATE kind SET v = 50 + mark.id FROM mark, note WHERE note.k = mark.k AND note.id = kind.id AND mark.id <= 50",
        "SELECT COUNT(*), SUM(v) FROM kind WHERE v > 50", "16,1198", 36)]
    [InlineData(200000, "DELETE FROM kind USING note, mark WHERE note.k = mark.k AND kind.id = mark.v AND note.id < 20",
        "SELECT COUNT(*), SUM(id) FROM kind", "1,20", 80)]
    [InlineData(150000, "DELETE FROM kind USING note, mark WHERE note.k = mark.k AND kind.id = mark.v AND note.id < 20",
        "SELECT COUNT(*), SUM(id) FROM kind", "1,20", 80)]
    [InlineData(400000, "MERGE INTO kind USING (SELECT mark.v AS v FROM note, mark WHERE note.k = mark.k GROUP BY mark.v) s ON s.v = kind.id " +
        "WHEN MATCHED THEN UPDATE SET v = 77 WHEN NOT MATCHED THEN INSERT (id, v) VALUES (s.v, 78)",
        "SELECT v, COUNT(*), SUM(id) FROM kind GROUP BY v ORDER BY 1", "77,20,210;78,5,90", 184)]
    public async Task Execute_WritingStatement_ShouldWriteEachRowOnce(int memory, string sql, string query, string expected, long pairs)
    {
        // Arrange
        await using var engine = await CreateAsync(memory, null);
        await using var session = await SeedAsync(engine);

        // Act
        await session.ExecuteAsync(sql);
        long compared = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;
        string rows = await RowsAsync(session, query);

        // Assert
        (rows, compared).ShouldBe((expected, pairs), sql);
    }

    /// <summary>
    /// Refuses a writing statement whose join has started again and then keeps more rows than the memory holds. It has written nothing.
    /// </summary>
    /// <param name="memory">The statement memory in bytes.</param>
    /// <param name="sql">The writing statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a refused writing statement writes nothing")]
    [InlineData(80000, "UPDATE kind SET v = 50 + mark.id FROM mark, note WHERE note.k = mark.k AND note.id = kind.id AND mark.id <= 50")]
    [InlineData(20000, "DELETE FROM kind USING note, mark WHERE note.k = mark.k AND kind.id = mark.v AND note.id < 20")]
    [InlineData(60000, "MERGE INTO kind USING (SELECT mark.v AS v FROM note, mark WHERE note.k = mark.k GROUP BY mark.v) s ON s.v = kind.id " +
        "WHEN MATCHED THEN UPDATE SET v = 77 WHEN NOT MATCHED THEN INSERT (id, v) VALUES (s.v, 78)")]
    public async Task Execute_WritingStatementThatDoesNotFit_ShouldWriteNothing(int memory, string sql)
    {
        // Arrange
        await using var engine = await CreateAsync(memory, null);
        await using var session = await SeedAsync(engine);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
        string rows = await RowsAsync(session, "SELECT COUNT(*), SUM(id), SUM(v) FROM kind");

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05067");
        rows.ShouldBe("20,210,40");
    }

    /// <summary>
    /// Runs a join inside a writing statement. Such a join has no temporary files, so it does not keep a table that needs more than half of the
    /// memory.
    /// </summary>
    /// <param name="sql">The writing statement.</param>
    /// <param name="expected">The rows that it leaves, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a join inside a writing statement keeps what fits")]
    [InlineData("DELETE FROM kind WHERE id IN (SELECT a.v FROM big a, big b WHERE a.x = b.id AND a.v + b.v = 9)", "19,209,39")]
    [InlineData("UPDATE kind SET v = 7 WHERE id IN (SELECT a.v FROM big a, big b WHERE a.x = b.id AND a.v + b.v = 9)", "20,210,46")]
    public Task Execute_JoinInsideAWrite_ShouldKeepWhatFits(string sql, string expected)
        => RunAsync(300000, hasFiles: true, async session =>
        {
            // Act
            await session.ExecuteAsync(sql);
            string paths = string.Join(',', session.LastStatementMetrics.ShouldNotBeNull().JoinAccessPaths);
            string rows = await RowsAsync(session, "SELECT COUNT(*), SUM(id), SUM(v) FROM kind");

            // Assert
            (paths, rows).ShouldBe(("join-seek:PrimaryKey_big_id_0", expected), sql);
        });

    /// <summary>
    /// Runs a definition before the join. A domain with a check keeps the values of a statement that uses it out of temporary files, and the
    /// body of a table function has the files of its statement.
    /// </summary>
    /// <param name="definition">The definition.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan that ran, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join memory: a definition decides about the temporary files of a join")]
    [InlineData("CREATE DOMAIN small AS INT CHECK (VALUE < 1000)",
        "SELECT COUNT(*), SUM(a.id) FROM big a, big b WHERE a.x = b.id", "a scan, b hash", "1200,720600")]
    [InlineData("CREATE DOMAIN small AS INT CHECK (VALUE < 1000)",
        "SELECT COUNT(*), SUM(a.id) FROM big a, big b WHERE a.x = b.id AND CAST(a.v AS small) < 1000", "a scan, b by key", "1200,720600")]
    [InlineData("CREATE FUNCTION found() RETURNS TABLE(n BIGINT) LANGUAGE SQL STABLE BEGIN ATOMIC " +
        "SELECT COUNT(*) FROM mark a, big b, note c WHERE a.k = b.v AND a.k = c.k; END",
        "SELECT n FROM found()", "a scan, c hash, b hash", "3840")]
    public Task Execute_Definition_ShouldDecideAboutTemporaryFiles(string definition, string sql, string plan, string expected)
        => RunAsync(300000, hasFiles: true, async session =>
        {
            // Arrange
            await session.ExecuteAsync(definition);

            // Act
            string ran = await JoinPlan.RunAsync(session, sql), rows = await RowsAsync(session, sql);

            // Assert
            (ran, rows).ShouldBe((plan, expected), sql);
        });

    private static Task CheckAsync(int memory, bool hasFiles, string sql, string plan, string expected)
        => RunAsync(memory, hasFiles, async session =>
        {
            // Act
            string ran = await JoinPlan.RunAsync(session, sql), rows = await RowsAsync(session, sql);

            // Assert
            (ran, rows).ShouldBe((plan, expected), sql);
        });

    private static async Task RunAsync(int memory, bool hasFiles, Func<SqlDatabaseSession, Task> check)
    {
        string? folder = hasFiles ? Directory.CreateTempSubdirectory("where-join-memory-").FullName : null;
        try
        {
            await using var engine = await CreateAsync(memory, folder);
            await using var session = await SeedAsync(engine);
            await check(session);
        }
        finally
        {
            if (folder is not null) { Directory.Delete(folder, recursive: true); }
        }
    }

    private static ValueTask<SqlDatabaseEngine> CreateAsync(int memory, string? folder)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("where-join-memory");
        builder.Options.StatementMemoryBudget = memory;
        if (folder is not null) { builder.Options.TempDirectory = folder; }
        return builder.BuildAsync();
    }

    // Only the lines of note and wide are long: 500 characters each.
    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db");
        // The restart, spill and refusal cases below size their grants for all three
        // cells, including the 500-character body. Exercise both widths explicitly.
        database.Catalog.ReadAllColumnsForTest = true;
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE note (id INT PRIMARY KEY, k INT, body VARCHAR(600))");
        await session.ExecuteAsync("CREATE TABLE mark (id INT PRIMARY KEY, k INT, v INT)");
        await session.ExecuteAsync("CREATE TABLE kind (id INT PRIMARY KEY, v INT)");
        await session.ExecuteAsync("CREATE TABLE part (note INT, nr INT, v INT, PRIMARY KEY (note, nr))");
        await session.ExecuteAsync("INSERT INTO note SELECT n, MOD(n * 7, 50), RPAD('n', 500, 'x') FROM GENERATE_SERIES(1, 70) AS s(n)");
        await session.ExecuteAsync("INSERT INTO mark SELECT n, MOD(n * 11, 60), MOD(n, 25) FROM GENERATE_SERIES(1, 140) AS s(n)");
        await session.ExecuteAsync("INSERT INTO kind SELECT n, MOD(n, 5) FROM GENERATE_SERIES(1, 20) AS s(n)");
        await session.ExecuteAsync("INSERT INTO part SELECT (n + 2) / 3, MOD(n, 3) + 1, MOD(n * 7, 50) FROM GENERATE_SERIES(1, 270) AS s(n)");
        await session.ExecuteAsync("CREATE TABLE wide (id INT PRIMARY KEY, k INT, body VARCHAR(600))");
        await session.ExecuteAsync("INSERT INTO wide SELECT n, MOD(n * 7, 90), RPAD('w', 500, 'x') FROM GENERATE_SERIES(1, 400) AS s(n)");
        await session.ExecuteAsync("CREATE TABLE big (id INT PRIMARY KEY, x INT, v INT)");
        await session.ExecuteAsync("INSERT INTO big SELECT n, MOD(n * 7, 1200) + 1, MOD(n, 25) FROM GENERATE_SERIES(1, 1200) AS s(n)");
        return session;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Narrow inputs use covered keys and fitting hashes")]
    [InlineData(15000, "SELECT COUNT(*), SUM(b.id) FROM note a, note b WHERE b.id = a.id AND b.id > 13",
        "b by key, a by key", "57,2394")]
    [InlineData(45000, "SELECT COUNT(*), SUM(kind.id) FROM mark a, kind, mark c WHERE kind.id = a.k AND c.v = kind.v",
        "c scan, kind hash, a hash", "274,2852")]
    [InlineData(60000, "SELECT COUNT(*), SUM(note.id) FROM note, mark b, mark c WHERE c.k = note.id AND b.k = note.id",
        "b scan, note hash, c hash", "336,9930")]
    // The order of a.id would save the sort, but it keeps the 1,200 rows of big in memory instead of the 400 of wide.
    [InlineData(60000, "SELECT a.k, b.v, a.id FROM wide a, big b WHERE a.k = b.v ORDER BY a.id LIMIT 3",
        "b scan, a hash", "7,7,1;7,7,1;7,7,1")]
    public Task Execute_NarrowInputs_ShouldFitInHalfTheGrant(int memory, string sql, string plan, string expected)
        => RunAsync(memory, false, async session =>
        {
            session.Database.Catalog.ReadAllColumnsForTest = false;
            (await JoinPlan.RunAsync(session, sql), await RowsAsync(session, sql)).ShouldBe((plan, expected), sql);
        });

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync())
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount)
                .Select(column => Convert.ToString(row.GetValue(column) ?? "NULL", CultureInfo.InvariantCulture))));
        }
        return string.Join(';', rows);
    }
}
