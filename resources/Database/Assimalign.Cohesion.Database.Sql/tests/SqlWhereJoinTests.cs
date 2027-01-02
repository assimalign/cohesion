using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Joins tables of a FROM list whose condition stands in WHERE. It is a key of the join as if it stood in ON.
/// </summary>
public sealed class SqlWhereJoinTests
{
    /// <summary>
    /// Joins the tables of a comma, a CROSS JOIN and an ON that is always true.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: a comma, a CROSS JOIN and ON TRUE join by the condition in WHERE")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE p.town = t.id", "22,3583", 22, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p CROSS JOIN town t WHERE p.town = t.id", "22,3583", 22, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p JOIN town t ON TRUE WHERE p.town = t.id", "22,3583", 22, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM town t, person p WHERE p.town = t.id", "22,3583", 22, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE p.name = t.name", "52,8120", 52, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * r.id) FROM person p, trip r WHERE r.person = p.id", "67,48397", 67, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * b.id) FROM person p, person b WHERE p.boss = b.id", "29,7690", 29, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE t.id = p.town AND p.name = t.name", "0,NULL", 0, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE p.town = t.id AND p.id < t.id", "8,1035", 22, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE p.id < t.id", "190,20615", 600, "join-scan")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE p.town = t.id OR p.boss = t.id", "39,6612", 600, "join-scan")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p, town t, trip r WHERE r.person = p.id AND t.id = r.town",
        "60,12549", 127, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM trip r, person p, town t WHERE r.person = p.id AND t.id = r.town",
        "60,12549", 127, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p, town t, trip r WHERE p.id < t.id AND r.person = p.id",
        "414,66917", 1014, "join-scan join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p, town t, trip r WHERE p.town = t.id", "1980,412560", 2002, "join-hash join-scan")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p JOIN trip r ON r.person = p.id, town t WHERE t.id = " +
        "p.town AND r.days = 2", "11,2086", 24, "join-seek:PrimaryKey_person_id_0 join-seek:PrimaryKey_town_id_0")]
    [InlineData("SELECT COUNT(*), SUM(p.id + b.id + t.id + r.id) FROM person p, person b, town t, trip r WHERE p.boss = b.id " +
        "AND b.town = t.id AND r.person = p.id AND r.town = t.id", "1,28", 51, "join-hash join-hash join-hash")]
    public Task Execute_ConditionInWhere_ShouldJoinByIt(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Puts an outer join before, behind, above and below the two tables of the condition.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: an outer join beside the condition keeps its rows")]
    [InlineData("SELECT COUNT(*), COUNT(r.id), SUM(p.id * t.id) FROM person p LEFT JOIN trip r ON r.person = p.id, town t WHERE " +
        "t.id = p.town", "50,50,8318", 72, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(r.id), SUM(p.id * t.id) FROM person p LEFT JOIN trip r ON r.person = p.id, town t WHERE " +
        "t.id = r.town", "60,60,9827", 127, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(r.id), SUM(p.id * t.id) FROM person p, town t LEFT JOIN trip r ON r.town = t.id AND " +
        "r.days = 1 WHERE p.town = t.id", "22,15,3583", 37, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(r.id), SUM(p.id * t.id) FROM person p CROSS JOIN town t LEFT JOIN trip r ON r.town = " +
        "t.id AND r.days = 1 WHERE p.town = t.id", "22,15,3583", 37, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(r.id), SUM(p.id * t.id) FROM (person p CROSS JOIN town t) LEFT JOIN trip r ON r.town = " +
        "t.id AND r.days = 1 WHERE p.town = t.id", "22,15,3583", 37, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(p.id), SUM(p.id * t.id) FROM person p CROSS JOIN town t RIGHT JOIN trip r ON r.town = " +
        "t.id WHERE p.town = t.id", "86,86,13991", 108, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(p.id), SUM(p.id * t.id) FROM person p CROSS JOIN town t RIGHT JOIN trip r ON r.town = " +
        "t.id WHERE p.town = t.id OR p.id IS NULL", "98,86,13991", 2940, "join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(p.id), SUM(p.id * t.id) FROM person p CROSS JOIN town t FULL JOIN trip r ON r.town = " +
        "t.id WHERE p.town = t.id", "86,86,13991", 108, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(p.id), SUM(p.id * t.id) FROM person p CROSS JOIN town t FULL JOIN trip r ON r.town = " +
        "t.id WHERE p.town = t.id OR p.id IS NULL", "98,86,13991", 2940, "join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(p.id), SUM(p.id * t.id) FROM trip r LEFT JOIN (person p CROSS JOIN town t) ON r.town = " +
        "t.id AND p.id = r.person WHERE p.town = t.id", "2,2,549", 24, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(t.id), SUM(p.id * r.id) FROM person p LEFT JOIN town t ON p.town = t.id CROSS JOIN trip " +
        "r WHERE r.person = p.id AND (t.id IS NULL OR t.size > 5)", "58,41,42044", 89, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(b.id), SUM(p.id * t.id) FROM (person p CROSS JOIN town t) CROSS JOIN (trip r LEFT JOIN " +
        "person b ON b.id = r.person) WHERE p.town = t.id AND r.id = p.id",
        "22,15,3583", 59, "join-hash join-seek:PrimaryKey_trip_id_0 join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(t.id), SUM(p.id * g.id) FROM person p LEFT JOIN town t ON t.id = p.town, tag g WHERE " +
        "(t.id > p.id OR t.id IS NULL) AND g.person = p.id", "10,4,1663", 36, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), COUNT(r.id), SUM(p.id) FROM person p LEFT JOIN trip r ON r.person = p.id WHERE " +
        "COALESCE(r.town, 5) = p.town", "3,3,47", 67, "join-hash")]
    public Task Execute_OuterJoinBesideTheCondition_ShouldKeepItsRows(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Joins inputs that are no stored tables.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: derived tables, functions and recursive queries join by the condition in WHERE")]
    [InlineData("SELECT COUNT(*), SUM(p.id * g.n) FROM person p, (SELECT town, COUNT(*) AS n FROM trip GROUP BY town) AS g " +
        "WHERE g.town = p.town", "26,1565", 26, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(t.id) FROM (SELECT DISTINCT town FROM person) AS d, town t WHERE t.id = d.town",
        "19,207", 19, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, LATERAL (SELECT r.town FROM trip r WHERE r.person = p.id) AS " +
        "l, town t WHERE t.id = l.town", "60,9827", 1407, "lateral-loop join-scan")]
    [InlineData("SELECT COUNT(*), SUM(p.id * l.id) FROM person p, LATERAL (SELECT r.town, r.id FROM trip r WHERE r.days < 3) AS " +
        "l WHERE l.town = p.town", "53,37476", 53, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, LATERAL (SELECT r.town FROM trip r WHERE r.person = p.id) AS " +
        "l, town t WHERE t.id = p.town", "50,8318", 1407, "lateral-loop join-scan")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, LATERAL (SELECT p.id + 1 AS n) AS l, town t WHERE l.n > " +
        "p.town AND t.id = l.n", "7,1594", 350, "lateral-loop join-scan")]
    [InlineData("SELECT COUNT(*), SUM(p.id * v.n) FROM (VALUES (1, 'n1'), (2, 'n2'), (3, 'n3')) AS v(n, name), person p WHERE " +
        "p.name = v.name", "9,258", 9, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * s.n) FROM GENERATE_SERIES(1, 60) AS s(n), person p WHERE p.boss = s.n", "29,7690", 29, "join-hash")]
    [InlineData("WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 40) SELECT COUNT(*), SUM(p.id * s.n) " +
        "FROM s, person p WHERE p.boss = s.n", "29,7690", 1200, "")]
    [InlineData("WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 40) SELECT COUNT(*), SUM(p.id * s.n + " +
        "t.id) FROM person p, s, town t WHERE p.boss = s.n AND t.id = p.town", "21,5856", 1221, "")]
    [InlineData("WITH RECURSIVE s(id) AS (SELECT p.id FROM person p, town t WHERE p.town = t.id AND t.size < 3 UNION SELECT " +
        "p.id FROM s, person p WHERE p.boss = s.id) SELECT COUNT(*), SUM(id) FROM s", "7,71", 212, "join-scan")]
    [InlineData("WITH near AS (SELECT p.id, t.size FROM person p, town t WHERE p.town = t.id) SELECT COUNT(*), SUM(near.id * " +
        "r.id) FROM near, trip r WHERE r.person = near.id", "50,34398", 72, "join-hash")]
    public Task Execute_DerivedInput_ShouldJoinByTheCondition(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Reads views whose body has the condition in its WHERE, also twice and through another view.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: a view with a comma joins by the condition in its WHERE")]
    [InlineData("SELECT COUNT(*), SUM(id * town) FROM home", "22,3583", 22, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(h.id * r.id) FROM home h, trip r WHERE r.person = h.id AND h.size > 4", "43,29695", 65,
        "join-seek:trip_person")]
    [InlineData("SELECT COUNT(*), SUM(h.id * g.id) FROM home h, home g WHERE h.town = g.town", "28,6954", 72, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(id * trip) FROM visit", "50,34398", 72, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(v.id * v.trip + t.id) FROM visit v, town t WHERE t.id = v.id", "36,18968", 108, "join-hash")]
    public Task Execute_ViewWithComma_ShouldJoinByTheCondition(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Relates the tables of a subquery with each other and with the outer row.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: a subquery with a comma joins by the condition in its WHERE")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM person p WHERE EXISTS (SELECT 1 FROM trip r, town t WHERE r.person = p.id AND " +
        "t.id = r.town AND t.size > 15)", "15,229", 15, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM person p WHERE NOT EXISTS (SELECT 1 FROM trip r, town t WHERE t.id = r.town " +
        "AND r.person = p.id AND t.size > 15)", "15,236", 15, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM person p WHERE p.id IN (SELECT r.person FROM trip r, town t WHERE t.id = " +
        "r.town AND t.name = p.name)", "4,96", 203, "join-hash")]
    [InlineData("SELECT SUM(p.id * (SELECT COUNT(*) FROM trip r, town t WHERE r.town = t.id AND r.person = p.id)) FROM person p",
        "946", 60, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id) FROM person p, town t WHERE p.town = t.id AND t.size > (SELECT AVG(r.town) FROM " +
        "trip r WHERE r.person = p.id)", "11,177", 22, "join-hash")]
    public Task Execute_SubqueryWithComma_ShouldJoinByTheCondition(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Gives the joined rows to every part of a query that reads them.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: groups, windows, sorts and locks read the joined rows")]
    [InlineData("SELECT t.name, COUNT(*) AS n FROM person p, town t WHERE p.town = t.id GROUP BY t.name HAVING COUNT(*) > 2 " +
        "ORDER BY t.name", "n0,3;n4,3;n7,3", 22, "join-hash")]
    [InlineData("SELECT DISTINCT t.name FROM person p, town t, trip r WHERE p.town = t.id AND r.person = p.id AND r.days = 5 " +
        "ORDER BY t.name", "n0;n1;n2;n3;n5;n6;n7;n8;n9", 22, "join-seek:PrimaryKey_person_id_0 join-seek:PrimaryKey_town_id_0")]
    [InlineData("SELECT p.id, t.id FROM person p, town t WHERE p.town = t.id ORDER BY t.id DESC, p.id LIMIT 3", "10,20;17,19;24,18", 22, "join-hash")]
    [InlineData("SELECT p.id, ROW_NUMBER() OVER (PARTITION BY t.name ORDER BY p.id) AS n FROM person p, town t WHERE p.town = " +
        "t.id AND p.id < 8 ORDER BY p.id", "1,1;2,1;5,1;6,2", 4, "join-seek:PrimaryKey_town_id_0")]
    [InlineData("SELECT p.id, t.id FROM person p, town t WHERE p.town = t.id AND p.id < 6 ORDER BY p.id FOR UPDATE", "1,7;2,14;5,10", 3, "join-seek:PrimaryKey_town_id_0")]
    [InlineData("SELECT COUNT(*) FROM (SELECT p.id FROM person p, town t WHERE p.town = t.id UNION ALL SELECT p.id FROM person " +
        "p, trip r WHERE r.person = p.id) AS u", "89", 89, "join-seek:trip_person")]
    [InlineData("SELECT GROUPING(t.name), COUNT(*) FROM person p, town t WHERE p.town = t.id AND t.id < 4 GROUP BY ROLLUP " +
        "(t.name) ORDER BY 1, 2", "0,1;0,1;1,2", 2, "join-hash")]
    public Task Execute_ConsumerOfTheJoin_ShouldReadTheJoinedRows(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Compares columns of different types, arrays, NULLs and expressions.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: columns of different types compare as the condition says")]
    [InlineData("SELECT COUNT(*), SUM(p.id * g.id) FROM person p, tag g WHERE g.person = p.id", "21,4470", 21, "join-seek:PrimaryKey_person_id_0")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE t.size = p.id", "20,2870", 20, "join-seek:PrimaryKey_person_id_0")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE p.code = t.code", "69,11016", 69, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(g.id * h.id) FROM tag g, tag h WHERE g.parts = h.parts", "125,21375", 125, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(g.id * h.id) FROM tag g, tag h WHERE g.parts = h.parts AND g.notes = h.notes", "25,5525", 25, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * b.id) FROM person p, person b WHERE p.boss IS NOT DISTINCT FROM b.boss", "30,9455", 900, "join-scan")]
    public Task Execute_ColumnTypes_ShouldCompareAsTheConditionSays(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Compares values that the statement computes from the columns of the two tables.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: computed values are keys when nothing can fail")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE CAST(p.town AS BIGINT) = t.id", "22,3583", 22, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE COALESCE(p.town, 1) = t.id", "24,3616", 24, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE COALESCE(p.town, p.boss) = t.id AND p.id < t.size", "9,1083", 23, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE p.town = t.id AND COALESCE(p.name, 'n1') = " +
        "COALESCE(t.name, 'n2')", "0,NULL", 22, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM (SELECT id, town, name FROM person) p, town t WHERE COALESCE(p.town, 1) " +
        "= t.id AND COALESCE(p.name, 'n1') = t.name", "0,NULL", 0, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM (SELECT id, town FROM person) p JOIN town t ON p.id < t.size WHERE " +
        "COALESCE(p.town, 1) = t.id", "8,1035", 24, "join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p, town t, trip r WHERE COALESCE(p.town, 1) = t.id AND " +
        "r.person = p.id", "54,10854", 78, "join-hash join-seek:trip_person")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p, trip r, town t WHERE r.person = p.id AND " +
        "COALESCE(p.town, r.town) = t.id", "53,10948", 120, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p JOIN town t ON COALESCE(p.town, 1) = t.id, trip r WHERE " +
        "r.person = p.id AND p.id < t.size", "18,3311", 42, "join-hash join-seek:trip_person")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p JOIN town t ON UPPER(p.name) = UPPER(t.name), trip r " +
        "WHERE r.person = p.id AND p.id < t.size", "21,3132", 166, "join-hash join-seek:trip_person")]
    [InlineData("SELECT COUNT(*), COUNT(r.id), SUM(p.id * t.id) FROM person p CROSS JOIN town t LEFT JOIN trip r ON r.person = " +
        "p.id WHERE COALESCE(p.town, 1) = t.id", "54,54,8384", 78, "join-hash join-seek:trip_person")]
    [InlineData("SELECT COUNT(*), COUNT(r.id), SUM(p.id * t.id) FROM (person p LEFT JOIN trip r ON r.person = p.id) CROSS JOIN " +
        "town t WHERE COALESCE(r.town, p.town) = t.id", "60,60,9827", 127, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE UPPER(p.name) = UPPER(t.name)", "52,8120", 600, "join-scan")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p, town t WHERE p.town + 1 = t.id", "22,3732", 600, "join-scan")]
    public Task Execute_ComputedValues_ShouldBeKeysWhenNothingCanFail(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Joins a table with an input behind the group of tables that the search orders: a derived table or an optional one.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <param name="paths">How the last join finds the rows of its tables.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: a table keeps its key from an input that the search does not order")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p JOIN (SELECT person, town FROM trip OFFSET 0) r ON r.person = p.id, " +
        "town t WHERE t.size = r.town",
        "60,9827", 127, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p JOIN (SELECT person, town FROM trip OFFSET 0) r ON r.person = p.id " +
        "CROSS JOIN town t WHERE t.id = r.town",
        "60,9827", 127, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p LEFT JOIN trip r ON r.person = p.id, town t WHERE t.id = " +
        "COALESCE(r.town, 1)",
        "60,9827", 127, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p JOIN (SELECT id, name FROM person OFFSET 0) b ON b.id = p.boss, town " +
        "t WHERE t.name = b.name",
        "50,6910", 79, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p JOIN (SELECT id, name FROM person OFFSET 0) b ON b.id = p.boss, town " +
        "t WHERE t.name = b.name AND t.id > p.town",
        "17,3606", 79, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p JOIN (SELECT id, name FROM person OFFSET 0) b ON b.id = p.boss, town " +
        "t WHERE t.name = b.name AND t.id = p.town",
        "4,527", 50, "join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id + r.id) FROM person p JOIN (SELECT id, name FROM person OFFSET 0) b ON b.id = " +
        "p.boss, town t, trip r WHERE t.name = b.name AND r.town = t.id AND r.days = 1",
        "34,6174", 113, "join-hash join-hash join-hash")]
    [InlineData("SELECT COUNT(*), SUM(p.id * t.id) FROM person p JOIN (trip r FULL JOIN tag g ON g.person = r.person) ON r.id = p.id, " +
        "town t WHERE t.id = r.town",
        "26,4120", 75, "join-seek:PrimaryKey_trip_id_0 join-hash join-hash")]
    public Task Execute_KeyOfAnUnorderedInput_ShouldJoinBehindIt(string sql, string expected, long pairs, string paths)
        => CheckAsync(sql, expected, pairs, paths);

    /// <summary>
    /// Changes the rows that the related sources of a writing statement name.
    /// </summary>
    /// <param name="sql">The writing statement.</param>
    /// <param name="check">The query that reads the changed table.</param>
    /// <param name="expected">The rows of the query, those of PostgreSQL 16.</param>
    /// <param name="pairs">The pairs of rows that the joins compare.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join: a writing statement changes the rows that its related sources name")]
    [InlineData("UPDATE town SET size = p.id FROM person p, trip r WHERE p.id = town.id AND r.person = p.id AND r.days = 1",
        "SELECT COUNT(*), SUM(id * size) FROM town", "20,2870.00", 17)]
    [InlineData("UPDATE town SET size = size + p.id FROM person p JOIN trip r ON r.id = p.boss WHERE p.id = town.id AND " +
        "r.town <> town.id",
        "SELECT COUNT(*), SUM(id * size) FROM town", "20,5475.00", 39)]
    [InlineData("DELETE FROM trip USING person p, town t WHERE trip.person = p.id AND p.town = t.id AND t.size > 12",
        "SELECT COUNT(*), SUM(id) FROM trip", "69,3124", 30)]
    [InlineData("INSERT INTO trip SELECT 200 + p.id, p.id, t.id, 9 FROM person p, town t WHERE p.town = t.id",
        "SELECT COUNT(*), SUM(id * town) FROM trip", "112,100514", 22)]
    [InlineData("MERGE INTO town USING (SELECT p.id, r.town FROM person p, trip r WHERE r.id = p.boss) AS s ON town.id = s.id " +
        "WHEN MATCHED THEN UPDATE SET size = s.town WHEN NOT MATCHED THEN INSERT VALUES (s.id, 'new', 'x', s.town)",
        "SELECT COUNT(*), SUM(id * size) FROM town", "30,5237.00", 48)]
    [InlineData("DELETE FROM person USING town t, trip r WHERE person.town = t.id AND r.town = t.id AND r.days = 4",
        "SELECT COUNT(*), SUM(id) FROM person", "17,270", 26)]
    [InlineData("UPDATE person SET boss = t.id FROM town t JOIN trip r ON r.town = t.id JOIN tag g ON TRUE WHERE g.person = " +
        "r.person AND r.id = person.id",
        "SELECT COUNT(boss), SUM(id * boss) FROM person", "29,6032", 65)]
    [InlineData("INSERT INTO town SELECT 100 + p.id, MAX(t.name), 'x', COUNT(*) FROM person p, town t, trip r WHERE p.name = " +
        "t.name AND r.person = p.id GROUP BY p.id",
        "SELECT COUNT(*), SUM(id * size) FROM town", "46,16066.00", 166)]
    public async Task Write_SourcesRelatedInWhere_ShouldChangeTheMatchingRows(string sql, string check, string expected, long pairs)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-join", new());
        await using var session = await SeedAsync(engine);

        // Act
        await session.ExecuteAsync(sql);
        long compared = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;
        string rows = await RowsAsync(session, check);

        // Assert
        rows.ShouldBe(expected);
        compared.ShouldBe(pairs, sql);
    }

    private async Task CheckAsync(string sql, string expected, long pairs, string paths)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-join", new());
        await using var session = await SeedAsync(engine);

        // Act
        string rows = await RowsAsync(session, sql);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();

        // Assert
        rows.ShouldBe(expected);
        (metrics.JoinCandidatePairs, string.Join(' ', metrics.JoinAccessPaths)).ShouldBe((pairs, paths), sql);
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE person (id INT PRIMARY KEY, boss INT, town INT, name VARCHAR(10), code CHAR(4))");
        await session.ExecuteAsync("CREATE TABLE town (id INT PRIMARY KEY, name VARCHAR(10), code VARCHAR(4), size NUMERIC(10,2))");
        await session.ExecuteAsync("CREATE TABLE trip (id INT PRIMARY KEY, person INT, town INT, days INT)");
        await session.ExecuteAsync("CREATE TABLE tag (id INT PRIMARY KEY, person BIGINT, parts INT[], notes BIGINT[])");
        await session.ExecuteAsync("INSERT INTO town SELECT n, 'n' || CAST(MOD(n, 10) AS VARCHAR(2)), CAST(MOD(n, 8) AS VARCHAR(4)), n FROM " +
            "GENERATE_SERIES(1, 20) AS s(n)");
        await session.ExecuteAsync("INSERT INTO person SELECT n, NULLIF(MOD(n * 3, 31), 5), NULLIF(MOD(n * 7, 25), 3), 'n' || CAST(MOD(n, 12) AS " +
            "VARCHAR(2)), CAST(MOD(n, 9) AS CHAR(4)) FROM GENERATE_SERIES(1, 30) AS s(n)");
        await session.ExecuteAsync("INSERT INTO trip SELECT n, NULLIF(MOD(n * 13, 40), 0), MOD(n * 5, 23) + 1, MOD(n, 6) FROM GENERATE_SERIES(1, 90) AS s(n)");
        await session.ExecuteAsync("INSERT INTO tag SELECT n, MOD(n * 11, 35), ARRAY[MOD(n, 5), 1], ARRAY[MOD(n, 7), 1] FROM GENERATE_SERIES(1, 25) AS s(n)");
        await session.ExecuteAsync("CREATE INDEX trip_person ON trip (person)");
        await session.ExecuteAsync("CREATE VIEW home AS SELECT p.id, p.name, t.id AS town, t.size FROM person p, town t WHERE p.town = t.id");
        await session.ExecuteAsync("CREATE VIEW visit AS SELECT h.id, h.size, r.id AS trip FROM home h, trip r WHERE r.person = h.id");
        return session;
    }

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync())
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount)
                .Select(column => Convert.ToString(row.GetValue(column) ?? "NULL", CultureInfo.InvariantCulture))));
        }
        return string.Join(';', rows);
    }
}
