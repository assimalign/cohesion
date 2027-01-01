using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Reads the plan of joins whose conditions stand in WHERE. The rows that are left of each table and its indexes decide which one is first.
/// </summary>
public sealed class SqlWhereJoinOrderTests
{
    /// <summary>
    /// Restricts a table that stands anywhere in the FROM list. Where no index leads to the others, a hash keeps what is left of it.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: the join starts at a restricted table when an index leads from it to the others")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id AND i.kind = 4", "i scan, f by sale_item", "120,181260")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, day d WHERE f.day = d.id AND d.month = 5", "f scan, d hash", "240,359040")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, day d WHERE f.day = d.id AND d.id < 5", "f scan, d hash by key", "120,177180")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM shop s, item i, day d, sale f WHERE f.shop = s.id AND f.item = i.id AND " +
        "f.day = d.id AND i.kind = 4", "i scan, f by sale_item, s hash, d hash", "120,181260")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, shop s, item i, day d WHERE f.shop = s.id AND f.item = i.id AND " +
        "f.day = d.id AND i.id = 7", "i by key, f loop by sale_item, s by key, d by key", "15,23190")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM day d, shop s, item i, sale f WHERE f.shop = s.id AND f.item = i.id AND " +
        "f.day = d.id AND f.id = 77", "f by key, d by key, s by key, i by key", "1,77")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM day d, shop s, item i, sale f WHERE f.shop = s.id AND f.item = i.id AND " +
        "f.day = d.id AND f.id BETWEEN 77 AND 90", "f by key, d by key, s by key, i by key", "14,1169")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, shop s, tiny t, item i WHERE f.item = i.id AND i.id BETWEEN 5 AND 9 " +
        "AND s.region = t.id AND s.id = f.shop", "i by key, f by sale_item, s hash, t hash", "30,44745")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM shop s, sale f, day d WHERE f.shop = s.id AND f.day = d.id AND f.id BETWEEN 5 AND 9",
        "f by key, s by key, d by key", "5,35")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f JOIN shop s ON s.id > 0, item i WHERE f.item = i.id AND f.shop = s.id " +
        "AND i.kind = 4", "i scan, f by sale_item, s hash by key", "120,181260")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i JOIN tiny t ON t.id = i.id WHERE f.item = i.id",
        "t scan, i by key, f by sale_item", "45,70095")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i LEFT JOIN day d ON d.id = i.id WHERE f.item = i.id AND d.month = 7",
        "d scan, i by key, f by sale_item", "120,179160")]
    [InlineData("SELECT COUNT(*), SUM(i.id) FROM item i, tiny q, tiny t WHERE t.id = i.id AND q.id = t.v AND t.id > 1",
        "t by key, q by key, i by key", "0,NULL")]
    public Task Execute_RestrictedTable_ShouldStartThereWhenAnIndexLeadsOn(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Joins tables that are alike, or that have no better order.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: of orders with the same cost the written one stays")]
    [InlineData("SELECT COUNT(*), SUM(a.id) FROM shop a, shop b WHERE a.id = b.id", "a scan, b hash", "40,820")]
    [InlineData("SELECT COUNT(*), SUM(b.id) FROM shop b, shop a WHERE a.id = b.id", "b scan, a hash", "40,820")]
    [InlineData("SELECT COUNT(*), SUM(a.id) FROM shop a, shop b, shop c WHERE a.region = b.region AND b.region = c.region",
        "a scan, b hash, c hash", "1000,20500")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id AND FALSE", "bound: f rows, i loop rows", "0,NULL")]
    public Task Execute_EqualCosts_ShouldKeepTheWrittenOrder(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Joins tables whose written order needs little more work than the best one.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: an order that is only a little cheaper runs too")]
    [InlineData("SELECT COUNT(*), SUM(i.id) FROM item i, day d WHERE d.month = i.id AND i.kind < 14", "d scan, i hash", "92,538")]
    [InlineData("SELECT COUNT(*), SUM(d.id) FROM day d, part p, sale s WHERE p.sale = d.id AND s.day = d.id", "p scan, d hash, s hash", "450,23010")]
    public Task Execute_SmallGain_ShouldTakeTheFoundOrder(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Gives the key of one table or of both. Where the written order already finds each row by a key, nothing is searched.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a join that names one row by its key starts there")]
    [InlineData("SELECT s.region FROM sale f, shop s WHERE f.shop = s.id AND f.id = 7", "bound: f by key, s by key", "2")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id AND i.id = 188 AND f.id = 17", "bound: f by key, i by key", "1,17")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM item i, sale f WHERE f.item = i.id AND i.id = 188 AND f.id = 17", "f by key, i by key", "1,17")]
    public Task Execute_RowByKey_ShouldStartAtTheKey(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Gives both columns of a key from one other table. Each column alone would say that more or fewer rows are found.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: two columns of one key find one row together")]
    [InlineData("SELECT COUNT(*), SUM(a.nr) FROM line a, line b WHERE a.sale = b.sale AND a.nr = b.nr AND NOT a.item < 50", "a by key, b by key", "4530,6810")]
    [InlineData("SELECT COUNT(*), SUM(a.nr) FROM line a, line b, item i WHERE a.sale = b.sale AND a.nr = b.nr AND a.item IN " +
        "(3, 5) AND i.id = b.item", "a scan, b by key, i hash", "60,60")]
    public Task Execute_KeyOfTwoColumns_ShouldFindOneRow(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Joins a table with a condition that hardly any row passes. When none does, the tables behind it are not read.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a large table waits for the tables that may have no row")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM part p, line l, line k WHERE p.nr = l.nr AND p.sale = 705 AND k.nr = p.nr " +
        "AND p.nr BETWEEN 3 AND 4", "p scan, l hash, k hash", "0,NULL")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM sale f, line l, part p WHERE p.sale = 2447 AND p.nr = l.nr AND p.sale = f.id " +
        "AND f.id = 2577", "f by key, p loop, l hash", "0,NULL")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM day d, sale k, sale f WHERE d.id BETWEEN 14 AND 16 AND f.id = 2744 AND d.id " +
        "= f.day AND f.amount < 2 AND f.id = k.amount", "f by key, d by key, k loop", "0,NULL")]
    public Task Execute_TableThatMayBeEmpty_ShouldReadTheLargeTableLast(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Names the larger table first and last. No index on it helps, so the hash keeps the other one.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a hash keeps the table that costs less")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.amount = i.kind", "f scan, i hash", "24000,36012000")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM item i, sale f WHERE f.amount = i.kind", "f scan, i hash", "24000,36012000")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, day d WHERE f.day = d.id", "f scan, d hash", "3000,4501500")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM day d, sale f WHERE f.day = d.id", "f scan, d hash", "3000,4501500")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM shop s, day d, sale f WHERE f.shop = s.id AND f.day = d.id AND s.id BETWEEN 5 AND 9",
        "f scan, s hash by key, d hash", "375,561750")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id", "f scan, i hash", "3000,4501500")]
    [InlineData("SELECT COUNT(*), SUM(p.b) FROM plain p, item i WHERE p.a = i.id", "p scan, i hash", "98,4900")]
    [InlineData("SELECT COUNT(*), SUM(p.b) FROM item i, plain p WHERE p.a = i.id", "p scan, i hash", "98,4900")]
    public Task Execute_Hash_ShouldKeepTheTableThatCostsLess(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Gives all columns of a key, the first one, the last one, and one column from each of two tables. A partial index needs its condition.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: an index finds the rows of its leading columns")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM line l, part p WHERE l.sale = p.sale AND l.nr = p.nr", "p scan, l by key", "200,30100")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM line l, part p WHERE l.sale = p.sale AND p.id < 9", "bound: p by key, l by key", "16,72")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM line l, part p WHERE l.nr = p.nr AND p.id < 9", "l scan, p hash by key", "15000,63000")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM line l, part p, tiny t WHERE l.sale = p.sale AND l.nr = t.id AND p.id < 9",
        "p by key, l by key, t hash", "16,72")]
    [InlineData("SELECT COUNT(*), SUM(g.id) FROM flag g, shop s, item i WHERE g.item = i.id AND i.id = 13 AND g.active AND " +
        "s.id = i.kind", "i by key, g by flag_active, s by key", "5,2020")]
    [InlineData("SELECT COUNT(*), SUM(g.id) FROM flag g, shop s, item i WHERE g.item = i.id AND i.id = 13 AND s.id = i.kind",
        "i by key, s by key, g hash", "5,2020")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i, flag g WHERE f.item = i.id AND g.item = i.id AND g.active " +
        "AND g.id = 20", "g by key, i by key, f by sale_item", "15,21900")]
    [InlineData("SELECT COUNT(*), SUM(l.sale) FROM line l, line k WHERE k.sale = l.sale AND k.item = 56", "k scan, l by key", "60,89580")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM line l, part p, item i WHERE p.sale = l.sale AND p.nr = l.nr AND i.id = l.item",
        "p scan, l by key, i hash", "200,30100")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM line l, part p, shop s WHERE p.sale = l.sale AND p.nr = l.nr AND s.id = l.item",
        "p scan, l by key, s hash", "40,6500")]
    public Task Execute_Index_ShouldFindTheRowsOfItsLeadingColumns(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Restricts a table by conditions of different kinds. The join starts there when few rows are left.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: each kind of condition on one table counts the rows that it keeps")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id AND (i.kind = 3 OR i.kind = 4)", "i scan, f by sale_item", "240,360600")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id AND i.kind BETWEEN 3 AND 5", "i scan, f by sale_item", "360,540780")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id AND i.name LIKE '%9'", "i scan, f by sale_item", "300,450900")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id AND i.kind IS NULL", "i scan, f by sale_item", "0,NULL")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE f.item = i.id AND i.kind IS NOT NULL", "f scan, i hash", "3000,4501500")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM shop s, sale f, item i WHERE f.shop = s.id AND f.item = i.id AND i.id IN (3, " +
        "5, 7, 9, 11, 13) AND f.id < 900", "i by key, f by sale_item, s by key", "25,11380")]
    public Task Execute_ConditionOnOneTable_ShouldCountTheRowsItKeeps(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Relates tables by a BOOLEAN, which has two values, and by a column that is unique only for some rows.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a column with few values joins last")]
    [InlineData("SELECT COUNT(*), SUM(g.id) FROM flag g, flag h, item i WHERE g.active = h.active AND g.item = i.id AND h.id " +
        "< 9 AND g.id < 30", "g by key, i by key, h hash by key", "146,2162")]
    [InlineData("SELECT COUNT(*), SUM(p.a) FROM plain p, badge b, part q WHERE p.a = b.item AND q.id = p.b", "p scan, q hash, b hash", "2000,21000")]
    public Task Execute_EqualColumns_ShouldAssumeTheirValues(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Divides by a column. In WHERE the joined rows are checked, in ON the written order stays.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a condition that can fail stays where it stands")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, shop s, item i WHERE f.item = i.id AND f.shop = s.id AND 100 / i.id " +
        "= 25 AND i.kind = 4", "i scan, f by sale_item, s hash", "15,22095")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f JOIN shop s ON 12 / s.id >= 0, item i WHERE f.item = i.id AND i.id = 7",
        "i by key, s loop, f hash by sale_item", "600,927600")]
    public Task Execute_ConditionThatCanFail_ShouldCheckIt(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Compares a column with COALESCE of another one, with a restricted table and with a third one.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: an equality with a computed value uses a hash")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE COALESCE(f.item, 0) = i.id", "f scan, i hash", "3000,4501500")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i WHERE COALESCE(f.item, 0) = i.id AND i.kind = 4", "f scan, i hash", "120,181260")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, item i, shop s WHERE COALESCE(f.item, 0) = i.id AND f.shop = s.id " +
        "AND s.region = 2", "s scan, f hash, i hash", "375,563625")]
    public Task Execute_ComputedValue_ShouldHashIt(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Adds a table that no equality relates with the others.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a table without an equality is compared with few rows")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, tiny t, item i WHERE f.item = i.id AND i.kind = 4", "i scan, f by sale_item, t loop", "360,543780")]
    [InlineData("SELECT COUNT(*), SUM(s.id) FROM day d, item i, shop s WHERE d.id < i.id AND i.id = s.id", "s scan, i by key, d loop", "780,21320")]
    [InlineData("SELECT COUNT(*), SUM(a.id) FROM shop c, shop a, shop b WHERE a.region = b.region AND b.region = c.region",
        "c scan, b hash, a hash", "1000,20500")]
    public Task Execute_UnrelatedTable_ShouldCompareItWithFewRows(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Joins in EXISTS, IN, a scalar subquery, a derived table and a WITH query. A table with a condition on the outer row counts with the rows for that row.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: the join of a subquery has an order of its own")]
    [InlineData("SELECT COUNT(*), SUM(i.id) FROM item i WHERE EXISTS (SELECT 1 FROM day d, sale f WHERE f.day = d.id AND " +
        "f.item = i.id AND d.month = 2)", "f by sale_item, d hash", "18,1620")]
    [InlineData("SELECT COUNT(*), SUM(i.id) FROM item i WHERE EXISTS (SELECT 1 FROM day d, shop s, sale f WHERE f.day = d.id " +
        "AND s.id = f.shop AND f.item = i.id AND d.month = 2)", "f by sale_item, d hash, s by key", "18,1620")]
    [InlineData("SELECT COUNT(*), SUM(s.id) FROM shop s WHERE EXISTS (SELECT 1 FROM tiny t, sale f WHERE f.amount = t.id AND " +
        "f.shop = s.id)", "f by value, t hash", "40,820")]
    [InlineData("SELECT COUNT(*), SUM(s.id) FROM shop s WHERE EXISTS (SELECT 1 FROM part p, part q, sale f WHERE q.id = p.nr " +
        "AND f.id = p.sale AND f.shop = s.id)", "f by value, p hash, q by key", "40,820")]
    [InlineData("SELECT s.id, (SELECT COUNT(*) FROM item i, sale f WHERE f.item = i.id AND f.shop = s.id AND i.kind < 3) FROM " +
        "shop s WHERE s.id < 4 ORDER BY 1", "f by value, i hash", "1,15;2,0;3,15")]
    [InlineData("SELECT COUNT(*), SUM(s.id) FROM shop s WHERE EXISTS (SELECT 1 FROM plain p, sale f WHERE f.amount = p.b AND " +
        "f.shop = s.id AND p.a > 20)", "f by value, p hash", "40,820")]
    [InlineData("SELECT CASE WHEN EXISTS (SELECT 1 FROM sale f, item i WHERE f.item = i.id) THEN 1 ELSE 0 END", "i scan, f by sale_item", "1")]
    [InlineData("SELECT SUM(n) FROM (SELECT (SELECT COUNT(*) FROM day a, plain b WHERE a.month = b.b AND b.a = o.region AND " +
        "a.id > o.id) AS n FROM shop o) q", "b by value, a hash", "68")]
    [InlineData("SELECT SUM(n) FROM (SELECT (SELECT COUNT(*) FROM day a, plain b, plain c WHERE b.b = c.a AND a.id = o.region " +
        "AND b.b = o.region AND a.month = b.b) AS n FROM shop o) q", "a by key, b loop by value, c hash", "70")]
    [InlineData("SELECT COUNT(*) FROM tiny t WHERE t.id IN (SELECT f.amount FROM sale f, day d WHERE f.day = d.id AND d.month = 3)", "f scan, d hash", "3")]
    [InlineData("WITH q AS (SELECT f.id AS n FROM sale f, day d WHERE f.day = d.id AND d.month = 3) SELECT COUNT(*), SUM(n) FROM q",
        "f scan, d hash", "270,405000")]
    [InlineData("SELECT COUNT(*) FROM (SELECT f.id FROM sale f, day d WHERE f.day = d.id AND d.month = 3 UNION SELECT i.id " +
        "FROM sale f, item i WHERE f.item = i.id AND i.kind = 4) q", "f scan, d hash + i scan, f by sale_item", "278")]
    [InlineData("SELECT COUNT(*), SUM((SELECT COUNT(*) FROM stock p, shop s WHERE p.live = o.active AND p.item = o.item AND " +
        "s.id = p.shop)) FROM flag o", "bound: p by key, s by key", "1000,1000")]
    public Task Execute_Subquery_ShouldOrderItsTables(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Joins a derived table, a function and a list of values that have few rows for certain. Each row leads to the index of the table.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a short input that is no table leads to an index")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, (SELECT id FROM item WHERE kind = 4 LIMIT 3) i WHERE f.item = i.id",
        "bound: i rows, f by sale_item", "45,66660")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM sale f, GENERATE_SERIES(5, 7) AS g(n) WHERE f.item = g.n",
        "bound: g rows, f by sale_item", "45,68475")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM (VALUES (5), (6)) AS v(n), sale f WHERE f.item = v.n",
        "bound: v rows, f by sale_item", "30,45285")]
    public Task Execute_ShortInputWithoutTable_ShouldLeadToTheIndex(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Joins a table with eight others that all have an index on the compared column.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="plan">The plan, see <see cref="JoinPlan"/>.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: nine tables start at the restricted one too")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM day d1, day d2, day d3, item i1, item i2, item i3, shop s1, shop s2, sale f " +
        "WHERE f.day = d1.id AND f.shop = d2.id AND f.amount = d3.id AND f.item = i1.id AND f.day = i2.id AND f.shop = " +
        "i3.id AND f.shop = s1.id AND f.amount = s2.id AND i1.kind = 4",
        "greedy: i1 scan, f by sale_item, s1 hash, s2 hash, d1 hash, d2 hash, d3 hash, i2 by key, i3 by key", "107,161136")]
    [InlineData("SELECT COUNT(*), SUM(f.id) FROM day d1, day d2, day d3, item i1, item i2, item i3, shop s1, shop s2, sale f " +
        "WHERE f.day = d1.id AND f.shop = d2.id AND f.amount = d3.id AND f.item = i1.id AND f.day = i2.id AND f.shop = " +
        "i3.id AND f.shop = s1.id AND f.amount = s2.id AND f.id = 77",
        "greedy: f by key, d1 by key, d2 by key, d3 by key, i1 by key, i2 by key, i3 by key, s1 by key, s2 by key", "1,77")]
    public Task Execute_NineTables_ShouldFollowTheFewestRows(string sql, string plan, string expected) => CheckAsync(sql, plan, expected);

    /// <summary>
    /// Writes a FROM list of four tables in each of its 24 orders.
    /// </summary>
    /// <param name="where">A further condition.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: every order of the FROM list gives the same work")]
    [InlineData("TRUE", "3000,4501500")]
    [InlineData("i.kind = 4", "120,181260")]
    [InlineData("f.id < 9", "8,36")]
    [InlineData("i.id < 9 AND s.region = 2", "15,21825")]
    public async Task Execute_EveryOrderOfTheFromList_ShouldDoTheSameWork(string where, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-join-order", new());
        await using var session = await SeedAsync(engine);
        var work = new HashSet<(long Pairs, long Records)>();
        int orders = 0;

        foreach (string from in Orders([], ["sale f", "shop s", "item i", "day d"]))
        {
            // Act
            string rows = await RowsAsync(session,
                $"SELECT COUNT(*), SUM(f.id) FROM {from} WHERE f.shop = s.id AND f.item = i.id AND f.day = d.id AND {where}");

            // Assert
            rows.ShouldBe(expected, from);
            var metrics = session.LastStatementMetrics.ShouldNotBeNull();
            work.Add((metrics.JoinCandidatePairs, metrics.RecordsExamined));
            orders++;
        }
        orders.ShouldBe(24);
        work.Count.ShouldBe(1, string.Join(' ', work));

        static IEnumerable<string> Orders(string[] taken, string[] left)
            => left.Length == 0 ? [string.Join(", ", taken)] : left.SelectMany(table => Orders([.. taken, table], [.. left.Where(other => other != table)]));
    }

    /// <summary>
    /// Joins tables for one enclosing row. One of them is compared with it, alone or together with an earlier one, and only the rows that pass
    /// reach the next step. A hash of computed values has no place for the comparison, so it comes one step later.
    /// </summary>
    /// <param name="shop">The enclosing row.</param>
    /// <param name="query">The FROM list and the conditions of the subquery.</param>
    /// <param name="plan">The plan of the subquery.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the join compares.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: the step of a table checks its condition on the enclosing row")]
    [InlineData(9, "item i, sale f, day d WHERE i.id = 7 AND f.item = i.id AND f.amount >= s.id AND d.id = f.day",
        "i by key, f by sale_item, d by key", "0,NULL", 15)]
    [InlineData(8, "item i, sale f, day d WHERE i.id = 7 AND f.item = i.id AND f.amount >= s.id AND d.id = f.day",
        "i by key, f by sale_item, d by key", "1,8", 5)]
    [InlineData(9, "day d, sale f, item i WHERE i.id = 7 AND f.item = i.id AND f.amount >= s.id AND d.id = f.day",
        "i by key, f by sale_item, d by key", "0,NULL", 15)]
    [InlineData(2, "sale f, day d, shop q WHERE f.day = d.id AND f.shop = q.id AND q.region = 2 AND q.region > s.id",
        "f scan, q hash, d by key", "0,NULL", 375)]
    [InlineData(1, "sale f, day d, shop q WHERE f.day = d.id AND f.shop = q.id AND q.region = 2 AND q.region > s.id",
        "f scan, q hash, d by key", "1,1", 2)]
    [InlineData(9, "item i, sale f, day d WHERE i.id = 7 AND f.item = i.id AND COALESCE(f.amount, i.kind) >= s.id AND d.id = f.day",
        "i by key, f by sale_item, d by key", "0,NULL", 15)]
    [InlineData(8, "item i, sale f, day d WHERE i.id = 7 AND f.item = i.id AND COALESCE(f.amount, i.kind) >= s.id AND d.id = f.day",
        "i by key, f by sale_item, d by key", "1,8", 5)]
    [InlineData(20, "item i, sale f, day d, shop q WHERE COALESCE(i.id, 0) = f.item AND i.kind > s.id AND d.id = f.day AND q.id = f.shop",
        "f scan, i hash, d hash, q hash", "1,20", 5)]
    [InlineData(24, "item i, sale f, day d, shop q WHERE COALESCE(i.id, 0) = f.item AND i.kind > s.id AND d.id = f.day AND q.id = f.shop",
        "f scan, i hash, d hash, q hash", "0,NULL", 6000)]
    public async Task Execute_ConditionOnTheEnclosingRow_ShouldEndAtTheStepOfItsTable(int shop, string query, string plan, string expected, long pairs)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-join-order", new());
        await using var session = await SeedAsync(engine);
        string sql = $"SELECT COUNT(*), SUM(s.id) FROM shop s WHERE s.id = {shop} AND EXISTS (SELECT 1 FROM {query})";
        (await JoinPlan.ReadAsync(session, sql)).ShouldBe(plan);

        // Act
        string rows = await RowsAsync(session, sql);
        long compared = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;

        // Assert
        rows.ShouldBe(expected);
        compared.ShouldBe(pairs);
    }

    /// <summary>
    /// Joins three tables for each row of another one. The join finds the rows of the keys that the row gives, and it checks every other
    /// comparison with the row as soon as the tables of the comparison are joined.
    /// </summary>
    /// <param name="query">The FROM list and the conditions of the subquery.</param>
    /// <param name="plan">The plan of the subquery.</param>
    /// <param name="expected">The joined rows of all runs, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that all runs compare.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a join for each enclosing row compares few rows")]
    [InlineData("item a, flag b, badge c WHERE b.item >= o.id AND b.id = o.region AND a.kind = c.item AND a.id = o.region AND a.id = b.id",
        "a by key, b by key, c hash", "550", 585)]
    [InlineData("tiny a, day b, badge c WHERE b.month = o.region AND a.v = b.id AND b.month < o.id AND b.id = c.id",
        "a scan, b by key, c by key", "4", 16)]
    [InlineData("badge a, twin b, tiny c WHERE c.v <= o.id AND a.item <= o.region AND a.item < c.v AND b.a = o.region AND a.item = b.b",
        "c scan, b loop by value, a hash", "650", 680)]
    [InlineData("tiny a, item b, flag c WHERE c.id <= o.id AND c.item = o.id AND a.v <> b.kind AND b.kind <> c.item",
        "a scan, c loop by value, b loop", "7432", 8400)]
    public async Task Execute_JoinForEachEnclosingRow_ShouldCompareFewRows(string query, string plan, string expected, long pairs)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-join-order", new());
        await using var session = await SeedAsync(engine);
        string sql = $"SELECT SUM(n) FROM (SELECT (SELECT COUNT(*) FROM {query}) AS n FROM shop o) q";
        (await JoinPlan.ReadAsync(session, sql)).ShouldBe(plan);

        // Act
        string rows = await RowsAsync(session, sql);
        long compared = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;

        // Assert
        rows.ShouldBe(expected);
        compared.ShouldBe(pairs);
    }

    /// <summary>
    /// Joins many small tables by one value. A search takes up to 64 tables, and up to 64 columns that are equal.
    /// </summary>
    /// <param name="count">The number of tables.</param>
    /// <param name="columns">The columns of each table that the next one has to equal.</param>
    /// <param name="plan">How the plan begins.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join order: a join of too many tables or columns keeps the written order and its conditions")]
    [InlineData(64, 1, "greedy: t1 scan, t2 ")]
    [InlineData(65, 1, "bound: t1 scan, t2 ")]
    [InlineData(32, 2, "greedy: t1 scan, t2 ")]
    [InlineData(33, 2, "bound: t1 scan, t2 ")]
    public async Task Execute_ManyTables_ShouldJoinByTheirConditions(int count, int columns, string plan)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-join-order", new());
        await using var session = await SeedAsync(engine);
        var conditions = Enumerable.Range(1, count - 1)
            .Select(table => $"t{table}.a = t{table + 1}.a" + (columns == 1 ? "" : $" AND t{table}.b = t{table + 1}.a"));
        string sql = $"SELECT COUNT(*), SUM(t1.a) FROM {string.Join(", ", Enumerable.Range(1, count).Select(static table => $"twin t{table}"))} " +
            $"WHERE {string.Join(" AND ", conditions)}";
        (await JoinPlan.ReadAsync(session, sql)).ShouldStartWith(plan);

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe("2,3");
    }

    private static async Task CheckAsync(string sql, string plan, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-join-order", new());
        await using var session = await SeedAsync(engine);

        // Act
        string found = await JoinPlan.ReadAsync(session, sql), rows = await RowsAsync(session, sql);

        // Assert
        (found, rows).ShouldBe((plan, expected), sql);
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE sale (id INT PRIMARY KEY, shop INT, item INT, day INT, amount INT)");
        await session.ExecuteAsync("CREATE TABLE shop (id INT PRIMARY KEY, name VARCHAR(10), region INT)");
        await session.ExecuteAsync("CREATE TABLE item (id INT PRIMARY KEY, name VARCHAR(10), kind INT)");
        await session.ExecuteAsync("CREATE TABLE day (id INT PRIMARY KEY, month INT)");
        await session.ExecuteAsync("CREATE TABLE tiny (id INT PRIMARY KEY, v INT)");
        await session.ExecuteAsync("CREATE TABLE line (sale INT, nr INT, item INT, PRIMARY KEY (sale, nr))");
        await session.ExecuteAsync("CREATE TABLE part (id INT PRIMARY KEY, sale INT, nr INT)");
        await session.ExecuteAsync("CREATE TABLE flag (id INT PRIMARY KEY, item INT, active BOOLEAN)");
        await session.ExecuteAsync("CREATE TABLE badge (id INT PRIMARY KEY, item INT, live BOOLEAN)");
        await session.ExecuteAsync("CREATE TABLE stock (live BOOLEAN, item INT, shop INT, PRIMARY KEY (live, item))");
        await session.ExecuteAsync("CREATE TABLE plain (a INT, b INT)");
        await session.ExecuteAsync("CREATE TABLE twin (a INT, b INT)");
        await session.ExecuteAsync("INSERT INTO sale SELECT n, MOD(n * 7, 40) + 1, MOD(n * 11, 200) + 1, MOD(n, 100) + 1, MOD(n, 9) FROM " +
            "GENERATE_SERIES(1, 3000) AS s(n)");
        await session.ExecuteAsync("INSERT INTO shop SELECT n, 'n' || CAST(n AS VARCHAR(4)), MOD(n, 8) FROM GENERATE_SERIES(1, 40) AS s(n)");
        await session.ExecuteAsync("INSERT INTO item SELECT n, 'n' || CAST(n AS VARCHAR(4)), MOD(n, 25) FROM GENERATE_SERIES(1, 200) AS s(n)");
        await session.ExecuteAsync("INSERT INTO day SELECT n, MOD(n, 12) FROM GENERATE_SERIES(1, 100) AS s(n)");
        await session.ExecuteAsync("INSERT INTO tiny SELECT n, n * 10 FROM GENERATE_SERIES(1, 3) AS s(n)");
        await session.ExecuteAsync("INSERT INTO line SELECT (n + 1) / 2, MOD(n, 2) + 1, MOD(n * 3, 200) + 1 FROM GENERATE_SERIES(1, 6000) AS s(n)");
        await session.ExecuteAsync("INSERT INTO part SELECT n, MOD(n * 13, 3000) + 1, MOD(n, 3) + 1 FROM GENERATE_SERIES(1, 300) AS s(n)");
        await session.ExecuteAsync("INSERT INTO flag SELECT n, MOD(n * 3, 200) + 1, MOD(n, 4) = 0 FROM GENERATE_SERIES(1, 1000) AS s(n)");
        await session.ExecuteAsync("INSERT INTO badge SELECT n, MOD(n, 20) + 1, n <= 20 FROM GENERATE_SERIES(1, 1000) AS s(n)");
        await session.ExecuteAsync("INSERT INTO stock SELECT MOD(n, 2) = 0, (n + 1) / 2, MOD(n, 40) + 1 FROM GENERATE_SERIES(1, 400) AS s(n)");
        await session.ExecuteAsync("INSERT INTO plain SELECT MOD(n * 3, 50), n FROM GENERATE_SERIES(1, 100) AS s(n)");
        await session.ExecuteAsync("INSERT INTO twin VALUES (1, 1), (2, 2)");
        await session.ExecuteAsync("CREATE INDEX sale_item ON sale (item)");
        await session.ExecuteAsync("CREATE INDEX flag_active ON flag (item) WHERE active");
        await session.ExecuteAsync("CREATE UNIQUE INDEX badge_live ON badge (item) WHERE live");
        return session;
    }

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
