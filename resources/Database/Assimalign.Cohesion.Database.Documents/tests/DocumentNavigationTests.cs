using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// Steps into the value of any expression: an array element, an array slice and a member.
/// </summary>
public sealed class DocumentNavigationTests
{
    private const string first = "{\"g\":\"x\",\"n\":1,\"a\":[1,2,3],\"i\":2,\"o\":{\"k\":5,\"b\":[10,{\"c\":\"deep\"},[7,8]]},\"s\":\"text\",\"z\":null}";
    private const string second = "{\"g\":\"y\",\"n\":2,\"a\":[4],\"i\":0,\"o\":{\"k\":6,\"b\":[]},\"s\":\"word\"}";
    private const string third = "{\"g\":\"x\",\"n\":3,\"a\":\"none\",\"i\":\"k\"}";

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: every value can be read by position and by name")]
    [InlineData("[1, 2, 3][0]", "1")]
    [InlineData("[1, 2, 3][-1]", "3")]
    [InlineData("(c.a)[0]", "1")]
    [InlineData("(c.a)[c.i]", "3")]
    [InlineData("c.a[c.i]", "3")]
    [InlineData("c.a[c.i - 1]", "2")]
    [InlineData("c.a[c.a[0]]", "2")]
    [InlineData("c.a[$p]", "2")]
    [InlineData("c.a[-c.i]", "2")]
    [InlineData("(c.o).k", "5")]
    [InlineData("(c.o).b[1].c", "\"deep\"")]
    [InlineData("(c.o.b[1]).c", "\"deep\"")]
    [InlineData("(c.o.b[c.i])[1]", "8")]
    [InlineData("(c).o.k", "5")]
    [InlineData("{'a': c.o}.a.k", "5")]
    [InlineData("{'a': {'b': 7}}.a", "{\"b\":7}")]
    [InlineData("$list[1]", "\"q\"")]
    [InlineData("$list[$p].x", null)]
    [InlineData("$object.list[2:][0]", "6")]
    [InlineData("(ARRAY x + 1 FOR x IN c.a END)[1]", "3")]
    [InlineData("ARRAY x + 1 FOR x IN c.a END[1]", "3")]
    [InlineData("ARRAY x[0] FOR x IN [[1], [2]] END", "[1,2]")]
    [InlineData("(FIRST x FOR x IN c.o.b WHEN x.c = 'deep' END).c", "\"deep\"")]
    [InlineData("CASE WHEN c.n = 1 THEN c.o ELSE c END.k", "5")]
    [InlineData("(SELECT RAW x FROM c.a AS x)[1]", "2")]
    [InlineData("(SELECT RAW COUNT(*) FROM c.a AS x)[0]", "3")]
    [InlineData("(SELECT x AS v FROM c.a AS x)[2].v", "3")]
    [InlineData("(SELECT RAW x FROM c.a AS x)[1:][0]", "2")]
    [InlineData("(SELECT RAW x FROM [7, 8] AS x)[1]", "8")]
    [InlineData("c.a[(SELECT RAW 2 FROM [0] AS x)[0]]", "3")]
    [InlineData("c.a[(SELECT RAW 1 FROM [0] AS x)[0]:(SELECT RAW 2 FROM [0] AS x)[0]]", "[2]")]
    [InlineData("c.a[(SELECT RAW 1 FROM [0] AS x)[0]:]", "[2,3]")]
    [InlineData("c.a[:(SELECT RAW 2 FROM [0] AS x)[0]]", "[1,2]")]
    [InlineData("(SELECT RAW x FROM c.a[1:] AS x)", "[2,3]")]
    [InlineData("(SELECT RAW c.a[c.i] FROM [0] AS x)[0]", "3")]
    [InlineData("(SELECT RAW [4, 5, 6][c.i:] FROM [0] AS x)[0]", "[6]")]
    [InlineData("(SELECT RAW [4, 5, 6][:c.i] FROM [0] AS x)[0]", "[4,5]")]
    [InlineData("(SELECT RAW {'q': c.o}.q.k FROM [0] AS x)[0]", "5")]
    [InlineData("1 + [1, 2][1] * 3", "7")]
    [InlineData("-[1, 2][1]", "-2")]
    [InlineData("[1, 2][0] = 1 AND c.a[c.i] IN [1, 3][1:]", "true")]
    public async Task Execute_Step_ShouldReadThePartAsync(string expression, string? expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var (value, beside) = await ReadAsync(fixture, expression);

        // Assert
        value.ShouldBe(expected is null ? "{}" : "{\"v\":" + expected + "}");
        beside.ShouldBe(value);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: what is no array, no object and no position follows the rules of a path")]
    [InlineData("[1, 2, 3][3]", null)]
    [InlineData("[1, 2, 3][-4]", null)]
    [InlineData("[1, 2, 3][1e20]", null)]
    [InlineData("[1, 2, 3][1.5]", "null")]
    [InlineData("[1, 2, 3]['1']", null)]
    [InlineData("[1, 2, 3][c.s]", "null")]
    [InlineData("[1, 2, 3][TRUE]", "null")]
    [InlineData("[1, 2, 3][NULL]", "null")]
    [InlineData("[1, 2, 3][c.z]", "null")]
    [InlineData("[1, 2, 3][1.0]", "2")]
    [InlineData("[1, 2, 3][c.nope]", null)]
    [InlineData("(c.s)[0]", null)]
    [InlineData("(c.s)['x']", null)]
    [InlineData("(c.z)[0]", null)]
    [InlineData("(c.o)[0]", null)]
    [InlineData("(c.nope)[0]", null)]
    [InlineData("(NULL)[0]", null)]
    [InlineData("5[0]", null)]
    [InlineData("(c.a).k", null)]
    [InlineData("(c.s).k", null)]
    [InlineData("(c.o).nope", null)]
    [InlineData("(c.o).K", null)]
    [InlineData("(c.nope).k", null)]
    [InlineData("[NULL][0]", "null")]
    [InlineData("{'k': NULL}.k", "null")]
    [InlineData("(SELECT RAW x FROM [] AS x)[0]", null)]
    [InlineData("(SELECT RAW x FROM [1] AS x WHERE FALSE)[0]", null)]
    public async Task Execute_StepWithoutAPart_ShouldFollowPathsAsync(string expression, string? expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var (value, beside) = await ReadAsync(fixture, expression);

        // Assert
        value.ShouldBe(expected is null ? "{}" : "{\"v\":" + expected + "}");
        beside.ShouldBe(value);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Slices: the end is exclusive and bounds outside the array are missing")]
    [InlineData("c.a[0:2]", "[1,2]")]
    [InlineData("c.a[1:]", "[2,3]")]
    [InlineData("c.a[:2]", "[1,2]")]
    [InlineData("c.a[:]", "[1,2,3]")]
    [InlineData("c.a[0:3]", "[1,2,3]")]
    [InlineData("c.a[-2:]", "[2,3]")]
    [InlineData("c.a[:-1]", "[1,2]")]
    [InlineData("c.a[-3:-1]", "[1,2]")]
    [InlineData("c.a[1:1]", "[]")]
    [InlineData("c.a[3:3]", "[]")]
    [InlineData("c.a[c.i - 1:c.i]", "[2]")]
    [InlineData("c.a[$p:]", "[2,3]")]
    [InlineData("c.a[0:2][1:][0]", "2")]
    [InlineData("c.o.b[1:2]", "[{\"c\":\"deep\"}]")]
    [InlineData("c.o.b[1:2][0].c", "\"deep\"")]
    [InlineData("['a,b', \"g\", {'q': ']\"'}, NULL, TRUE, -1.50][0:6]", "[\"a,b\",\"x\",{\"q\":\"]\\\"\"},null,true,-1.50]")]
    [InlineData("['a long first element', 'and a long second one', 3, 4, 5][2:4]", "[3,4]")]
    [InlineData("[1, NULL, 2][1:2]", "[null]")]
    [InlineData("[][:]", null)]
    [InlineData("[][0:0]", "[]")]
    [InlineData("[][0:]", null)]
    [InlineData("c.a[3:]", null)]
    [InlineData("c.a[2:1]", null)]
    [InlineData("c.a[0:4]", null)]
    [InlineData("c.a[-4:]", null)]
    [InlineData("c.a[:-4]", null)]
    [InlineData("c.a[c.nope:]", null)]
    [InlineData("c.a[0:c.nope]", null)]
    [InlineData("c.a[NULL:]", "null")]
    [InlineData("c.a[0:c.z]", "null")]
    [InlineData("c.a[0:1.5]", "null")]
    [InlineData("c.a['0':1]", "null")]
    [InlineData("c.s[0:1]", null)]
    [InlineData("c.o[0:1]", null)]
    [InlineData("c.nope[0:1]", null)]
    [InlineData("c.nope[NULL:1]", null)]
    [InlineData("c.z[0:1]", null)]
    [InlineData("c.a[0:1].x", null)]
    [InlineData("c.o.b[:].c", null)]
    [InlineData("c.o.b[:][1].c", "\"deep\"")]
    public async Task Execute_Slice_ShouldFollowTheBoundsAsync(string expression, string? expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var (value, beside) = await ReadAsync(fixture, expression);

        // Assert
        value.ShouldBe(expected is null ? "{}" : "{\"v\":" + expected + "}");
        beside.ShouldBe(value);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: every clause of a query reads them")]
    [InlineData("SELECT RAW c.n FROM items AS c WHERE (SELECT RAW COUNT(*) FROM c.a AS i)[0] > 2", new[] { "1" })]
    [InlineData("SELECT RAW c.n FROM items AS c WHERE c.a[c.i] = 3 OR (c.o).k = 6 ORDER BY c.n", new[] { "1", "2" })]
    [InlineData("SELECT RAW c.n FROM items AS c WHERE c.a[c.i] IS MISSING", new[] { "3" })]
    [InlineData("SELECT RAW c.n FROM items AS c WHERE 2 IN c.a[1:]", new[] { "1" })]
    [InlineData("SELECT RAW c.n FROM items AS c WHERE 4 IN (SELECT RAW s.a FROM items AS s WHERE s.n = 2)[0] ORDER BY c.n", new[] { "1", "2", "3" })]
    [InlineData("SELECT c.n, (SELECT RAW COUNT(*) FROM c.a AS i)[0] AS size FROM items AS c ORDER BY (SELECT RAW COUNT(*) FROM c.a AS i)[0] DESC, c.n", new[] { "1 3", "2 1", "3 1" })]
    [InlineData("SELECT RAW c.n FROM items AS c ORDER BY c.a[-1] DESC", new[] { "2", "1", "3" })]
    [InlineData("SELECT c.a[c.i] AS part, COUNT(*) AS size FROM items AS c GROUP BY c.a[c.i] ORDER BY size, part", new[] { "null 1", "3 1", "4 1" })]
    [InlineData("SELECT c.a[c.i] + 1 AS part FROM items AS c GROUP BY c.a[c.i] HAVING c.a[c.i] > 3", new[] { "5" })]
    [InlineData("SELECT c.a[0:1][0] AS part FROM items AS c GROUP BY c.a[0:1] ORDER BY part", new[] { "null", "1", "4" })]
    [InlineData("SELECT c.a[0:1][(SELECT RAW 0 FROM [1] AS y)[0]] AS part FROM items AS c GROUP BY c.a[0:1] ORDER BY part", new[] { "null", "1", "4" })]
    [InlineData("SELECT (c.o).k FROM items AS c GROUP BY (c.o).k ORDER BY c.o.k", new[] { "null", "5", "6" })]
    [InlineData("SELECT RAW ARRAY_AGG(c.n)[-1] FROM items AS c", new[] { "3" })]
    [InlineData("SELECT RAW ARRAY_AGG(c.n)[COUNT(*) - 2:] FROM items AS c", new[] { "[2,3]" })]
    [InlineData("SELECT RAW ARRAY_AGG(c.a[c.i])[0] FROM items AS c WHERE c.n = 1", new[] { "3" })]
    [InlineData("SELECT g[0].c.g AS name, g[0:1][0].c.a[-1] AS part FROM items AS c WHERE c.n < 3 GROUP BY c.n GROUP AS g ORDER BY name", new[] { "x 3", "y 4" })]
    [InlineData("SELECT RAW [ROW_NUMBER() OVER (ORDER BY c.n), 5][0] FROM items AS c", new[] { "1", "2", "3" })]
    [InlineData("SELECT RAW [5, 6, 7][ROW_NUMBER() OVER (ORDER BY c.n) - 1] FROM items AS c", new[] { "5", "6", "7" })]
    [InlineData("SELECT RAW [5, 6, 7][0:ROW_NUMBER() OVER (ORDER BY c.n)] FROM items AS c", new[] { "[5]", "[5,6]", "[5,6,7]" })]
    [InlineData("SELECT RAW [5, 6, 7][ROW_NUMBER() OVER (ORDER BY c.n) - 1:] FROM items AS c", new[] { "[5,6,7]", "[6,7]", "[7]" })]
    [InlineData("SELECT RAW ROW_NUMBER() OVER (PARTITION BY c.a[1:2] ORDER BY c.a[0]) FROM items AS c", new[] { "1", "2", "1" })]
    [InlineData("SELECT RAW x FROM items AS c UNNEST c.a[1:] AS x", new[] { "2", "3" })]
    [InlineData("SELECT RAW x FROM items AS c UNNEST [c.a, []][0][0:1] AS x ORDER BY x", new[] { "1", "4" })]
    [InlineData("SELECT RAW c.n FROM items AS c UNNEST (c.o).b AS part", new[] { "1", "1", "1" })]
    [InlineData("SELECT RAW b FROM items AS c UNNEST (c.o).b LIMIT 1", new[] { "10" })]
    [InlineData("SELECT RAW x FROM (SELECT RAW c.a FROM items AS c WHERE c.n = 1)[0] AS x", new[] { "1", "2", "3" })]
    [InlineData("SELECT RAW x FROM (SELECT RAW c FROM items AS c WHERE c.n = 1)[0].a[1:] AS x", new[] { "2", "3" })]
    [InlineData("SELECT c.n, d.n AS other FROM items AS c JOIN items AS d ON META(d).id = ['0001', '0002'][c.i] WHERE c.n = 2", new[] { "2 2" })]
    [InlineData("SELECT RAW ANY x IN c.o.b[1:] SATISFIES x[1] = 8 END FROM items AS c WHERE c.n = 1", new[] { "True" })]
    [InlineData("SELECT DISTINCT RAW c.a[5] IS MISSING FROM items AS c", new[] { "True" })]
    [InlineData("SELECT RAW [1, 2][0] FROM items AS c WHERE c.n = 1 UNION ALL SELECT RAW (c.a)[0] FROM items AS c WHERE c.n = 2", new[] { "1", "4" })]
    public async Task Execute_StepInAClause_ShouldReturnRowsAsync(string query, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(query);

        // Assert
        rows.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: a projection without an alias takes the name of its last member")]
    [InlineData("SELECT (c.o).k FROM items AS c LIMIT 1", "k")]
    [InlineData("SELECT {'part': c.o}.part.k FROM items AS c LIMIT 1", "k")]
    [InlineData("SELECT (SELECT c.n FROM [1] AS x)[0].n FROM items AS c LIMIT 1", "n")]
    [InlineData("SELECT c.a[c.i] FROM items AS c LIMIT 1", "column1")]
    [InlineData("SELECT c.a[1:] FROM items AS c LIMIT 1", "column1")]
    [InlineData("SELECT c.o.b[c.i].k[0:1] FROM items AS c LIMIT 1", "column1")]
    public async Task Execute_StepAsProjection_ShouldNameTheColumnAsync(string query, string expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        await using var result = (DatabaseResultSet)await fixture.Session.ExecuteAsync(query, null, CancellationToken.None);

        // Assert
        result.Columns.ShouldHaveSingleItem().Name.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Navigation: Should ask for a parameter in a step before it reads a row (#1817)")]
    [InlineData("c.a[$absent]")]
    [InlineData("c.a[$absent:]")]
    [InlineData("c.a[:$absent]")]
    [InlineData("$absent.k")]
    public async Task Execute_StepWithoutParameter_ShouldRefuseWithoutRowsAsync(string expression)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync("SELECT RAW " + expression + " FROM items AS c WHERE c.n = 99"));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD01005");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Navigation: Should know the type of a slice before it reads a row (#1817)")]
    public async Task Execute_StepColumns_ShouldHaveTheirTypeAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        await using var result = (DatabaseResultSet)await fixture.Session.ExecuteAsync(
            "SELECT c.a[1:] AS part, c.a[-1] AS last FROM items AS c LIMIT 0", cancellationToken: CancellationToken.None);

        // Assert
        result.Columns.Select(column => column.Type).ShouldBe([DatabaseType.Json, DatabaseType.Null]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: a grouped query reads only the parts it groups by")]
    [InlineData("SELECT c.a[c.i] FROM items AS c GROUP BY c.a[c.n]")]
    [InlineData("SELECT c.a[0:1] FROM items AS c GROUP BY c.a[0:2]")]
    [InlineData("SELECT c.a[0:] FROM items AS c GROUP BY c.a[:0]")]
    [InlineData("SELECT c.a[:1] FROM items AS c GROUP BY c.a[1:]")]
    [InlineData("SELECT (c.o).k FROM items AS c GROUP BY {'k': 1}.k")]
    [InlineData("SELECT [c.n][0] FROM items AS c GROUP BY [c.n][1]")]
    [InlineData("SELECT [c.n].a FROM items AS c GROUP BY [c.n].b")]
    [InlineData("SELECT [c.n][0:] FROM items AS c GROUP BY [c.n][0]")]
    public async Task Execute_StepOutsideTheGroupKeys_ShouldRefuseAsync(string query)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query));

        // Assert
        error.Message.ShouldContain("may only read grouping expressions");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Steps: writes read them for keys, values and conditions")]
    public async Task Execute_StepInAWrite_ShouldStoreThePartAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var updated = await fixture.RowsAsync("UPDATE items AS c SET c.size = (SELECT RAW COUNT(*) FROM c.a AS i)[0], c.tail = c.a[-1], c.head = c.a[0:1] "
            + "WHERE (c.o).k IN [5, 6][0:2] RETURNING c.n, c.size, c.tail, c.head");
        var deleted = await fixture.RowsAsync("DELETE FROM items AS c WHERE (SELECT RAW x FROM [3] AS x)[0] = c.n RETURNING (c).n");
        var inserted = await fixture.RowsAsync("INSERT INTO items (KEY, VALUE) VALUES (['8', '9'][1], {'x': [1, 2, 3][1:], 'y': {'q': 1}.q, 'm': [1][4]}) RETURNING RAW items");
        var copied = await fixture.RowsAsync("UPSERT INTO items (KEY k, VALUE v) SELECT ['c', META(s).id][1] AS k, [s, 0][0] AS v FROM items AS s WHERE s.y = 1 RETURNING RAW items.x[-1]");
        var merged = await fixture.RowsAsync("MERGE INTO items AS c USING (SELECT RAW [q, 20][0:2] FROM ['0000', '7'] AS q) AS s ON KEY s[0] "
            + "WHEN MATCHED THEN UPDATE SET c.m = s[-1] WHEN NOT MATCHED THEN INSERT {'m': s[1:]} RETURNING RAW c.m");

        // Assert
        updated.ShouldBe(["1 3 3 [1]", "2 1 4 [4]"], ignoreOrder: true);
        deleted.ShouldBe(["3"]);
        inserted.ShouldBe(["{\"x\":[2,3],\"y\":1}"]);
        copied.ShouldBe(["3"]);
        merged.ShouldBe(["20", "[20]"], ignoreOrder: true);
        (await fixture.RowsAsync("SELECT RAW c.n FROM items AS c WHERE c.size = 3 AND c.tail = 3 AND c.head = [1]")).ShouldBe(["1"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: META inside them needs a bound name")]
    [InlineData("UPDATE items AS c SET c.x = [META({0}).id][0]")]
    [InlineData("UPDATE items AS c SET c.x = c.a[LENGTH(META({0}).id)]")]
    [InlineData("UPDATE items AS c SET c.x = c.a[LENGTH(META({0}).id):]")]
    [InlineData("UPDATE items AS c SET c.x = c.a[0:LENGTH(META({0}).id)]")]
    public async Task Execute_StepOverMetadataInSet_ShouldMatchThePlainValueAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        string? plain = await OutcomeAsync(fixture, "UPDATE items AS c SET c.x = LENGTH(META(other).id)");

        // Act
        string? bound = await OutcomeAsync(fixture, string.Format(CultureInfo.InvariantCulture, statement, "c"));
        string? unbound = await OutcomeAsync(fixture, string.Format(CultureInfo.InvariantCulture, statement, "other"));

        // Assert
        bound.ShouldBeNull();
        plain.ShouldNotBeNull();
        unbound.ShouldBe(plain);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Steps: the last member names a MERGE source")]
    public async Task Execute_MergeSourceEndingWithAMember_ShouldBindItsNameAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var merged = await fixture.RowsAsync(
            "MERGE INTO items AS t USING {'docs': [{'k': '0000', 'n': 20}, {'k': 'new', 'n': 30}]}.docs ON KEY docs.k " +
            "WHEN MATCHED THEN UPDATE SET n = docs.n WHEN NOT MATCHED THEN INSERT {'n': docs.n} RETURNING RAW t.n");

        // Assert
        merged.ShouldBe(["20", "30"], ignoreOrder: true);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: they do not change the access a statement chooses")]
    [InlineData("d.n = 5 AND (SELECT RAW COUNT(*) FROM d.a AS i)[0] > 2", "by_n: =5")]
    [InlineData("(SELECT RAW COUNT(*) FROM d.a AS i)[0] > 2 AND d.n = 5", "by_n: =5")]
    [InlineData("d.n = 5 AND d.a[d.n] IS MISSING", "by_n: =5")]
    [InlineData("d.n = 5 AND (SELECT RAW COUNT(*) FROM items AS i)[0] > 2", "by_n: =5")]
    [InlineData("d.n IN [1, 2] AND (SELECT RAW 1 FROM d.a AS i)[0] = 1", "by_n: IN(1,2)")]
    [InlineData("META(d).id = '0003' AND (SELECT RAW COUNT(*) FROM d.a AS i)[0] > 2", "ids 0003")]
    [InlineData("(SELECT RAW COUNT(*) FROM d.a AS i)[0] > 2", "scan")]
    [InlineData("(d.o).k = 5", "by_ok: =5")]
    [InlineData("(d.o.k) = 5", "by_ok: =5")]
    [InlineData("(d).o.k = 5", "by_ok: =5")]
    [InlineData("d.n = [4, 5][1]", "by_n: =5")]
    [InlineData("d.n = {'x': 5}.x", "by_n: =5")]
    [InlineData("d.n = $object.k", "by_n: =5")]
    [InlineData("d.n = $list[0]", "by_n: =5")]
    [InlineData("d.n IN [[1, 2], [3]][0]", "by_n: IN(1,2)")]
    [InlineData("d.n IN [0, 1, 2][1:]", "by_n: IN(1,2)")]
    [InlineData("META(d).id = ['0001', '0002'][1]", "ids 0002")]
    [InlineData("d.n = d.a[0]", "scan")]
    [InlineData("d.n = [d.n][0]", "scan")]
    [InlineData("d.n = (SELECT RAW 5 FROM [1] AS x)[0]", "scan")]
    public async Task Plan_StepInAPredicate_ShouldKeepTheAccessAsync(string condition, string expected)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(200, i => $"{{\"n\":{i},\"a\":[{i},1,2],\"o\":{{\"k\":{i}}}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        await fixture.ExecuteAsync("CREATE INDEX by_ok ON items (o.k)");
        using var values = JsonDocument.Parse("{\"object\":{\"k\":5},\"list\":[5]}");
        var parameters = values.RootElement.EnumerateObject().ToDictionary(value => value.Name, value => (object?)value.Value);

        // Act
        string access = await fixture.AccessAsync("SELECT RAW META(d).id FROM items AS d WHERE " + condition, parameters);

        // Assert
        access.ShouldBe(expected);
        (await fixture.RowsAsync("SELECT RAW META(d).id FROM items AS d WHERE " + condition + " ORDER BY META(d).id", parameters))
            .ShouldBe(await fixture.RowsAsync("SELECT RAW META(d).id FROM items AS d WHERE FALSE OR (" + condition + ") ORDER BY META(d).id", parameters));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Steps: EXPLAIN shows the subquery below a subscript and the index beside it")]
    public async Task Explain_SubscriptedSubquery_ShouldShowBothAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        const string query = "SELECT RAW c.a[(SELECT RAW 0 FROM [1] AS y)[0]] FROM items AS c WHERE c.n = 1 AND (SELECT RAW COUNT(*) FROM c.a AS i)[0] > 2";

        // Act
        var nodes = await fixture.ExplainAsync(query);

        // Assert
        nodes.ShouldContain(node => node.Operator == "IndexSeek" && node.Index == "by_n");
        var subqueries = nodes.Where(node => node.Operator == "SubqueryExpression").ToList();
        subqueries.Count.ShouldBe(2);
        subqueries.ShouldContain(node => node.Detail!.StartsWith("projection; cached_for_statement; correlation=none", StringComparison.Ordinal));
        subqueries.ShouldContain(node => node.Detail!.StartsWith("WHERE; per_evaluation; correlation=c", StringComparison.Ordinal));
        (await fixture.RowsAsync(query)).ShouldBe(["1"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: an index key takes a path only")]
    [InlineData("CREATE INDEX bad ON items ((o).k[0:1])", "CD00002")]
    [InlineData("CREATE INDEX bad ON items (a[0:1])", "CD00002")]
    [InlineData("CREATE INDEX bad ON items (a[i])", "CD00002")]
    [InlineData("CREATE INDEX bad ON items (DISTINCT ARRAY x[n] FOR x IN a END)", "CD03027")]
    [InlineData("CREATE INDEX bad ON items (DISTINCT ARRAY x FOR x IN a[0:1] END)", "CD03027")]
    public async Task Execute_StepAsIndexKey_ShouldRefuseAsync(string statement, string code)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => fixture.ExecuteAsync(statement));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: the value of a subquery leaves the statement's memory when its part is read")]
    [InlineData("SELECT RAW (SELECT RAW payload(s) FROM [1, 2, 3, 4] AS s)[0].k FROM items AS c", 100)]
    [InlineData("SELECT RAW (SELECT RAW payload(s) FROM [1, 2, 3, 4] AS s WHERE c.n > 0)[0].k FROM items AS c", 100)]
    [InlineData("SELECT RAW c.n FROM items AS c WHERE (SELECT RAW payload(s) FROM [1, 2, 3, 4] AS s WHERE c.n > 0)[0].k = '1'", 100)]
    [InlineData("SELECT RAW c.n FROM items AS c ORDER BY (SELECT RAW payload(s) FROM [1, 2, 3, 4] AS s WHERE c.n > 0)[3].k", 100)]
    [InlineData("SELECT c.n % 50 AS p FROM items AS c GROUP BY c.n % 50, (SELECT RAW payload(c.n % 50) FROM [1, 2, 3, 4] AS s)[0].k", 50)]
    [InlineData("SELECT RAW (SELECT RAW payload(s) FROM [1, 2, 3, 4] AS s WHERE c.n > 0)[0:1][0].k FROM items AS c", 100)]
    [InlineData("SELECT DISTINCT RAW [payload(c.n)][0].k FROM items AS c", 100)]
    [InlineData("SELECT RAW payload(c.n).k FROM items AS c ORDER BY payload(c.n).k", 100)]
    [InlineData("SELECT RAW ARRAY_AGG(payload(c.n).k)[0] FROM items AS c GROUP BY payload(c.n).k", 100)]
    public async Task Execute_PartOfALargeValue_ShouldNotKeepTheValueAsync(string query, int expected)
    {
        // Arrange: 100 rows would hold more than 1.6 MB if a part kept the value that it comes from.
        await using var engine = CreateEngine("part-memory", 512 * 1024);
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await FillAsync(session, 100);
        var request = DocumentQueryRequest.FromOql(query);

        // Act / Assert
        await database.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(CancellationToken.None);
            await using (var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, CancellationToken.None))
            {
                int count = 0;
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { count++; }
                count.ShouldBe(expected);
            }

            memory.Bytes.ShouldBe(0);
            return true;
        }, CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: a value over the budget is refused before its part is read, and released")]
    [InlineData("SELECT RAW (SELECT RAW payload(s) FROM [1, 2, 3, 4, 5, 6, 7, 8] AS s)[0].k FROM items AS c")]
    [InlineData("SELECT RAW (SELECT RAW payload(s) FROM [1, 2, 3, 4, 5, 6, 7, 8] AS s WHERE c.n >= 0)[0].k FROM items AS c")]
    [InlineData("SELECT RAW c.n FROM items AS c WHERE [1][(SELECT RAW payload(s) FROM [1, 2, 3, 4, 5, 6, 7, 8] AS s WHERE c.n >= 0)[0].k] = 1")]
    public async Task Execute_ValueOverTheBudget_ShouldRefuseAndReleaseAsync(string query)
    {
        // Arrange
        await using var engine = CreateEngine("part-budget", 96 * 1024);
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await FillAsync(session, 2);
        var request = DocumentQueryRequest.FromOql(query);

        // Act / Assert
        await database.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(CancellationToken.None);
            var error = await Should.ThrowAsync<DatabaseException>(async () =>
                await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, CancellationToken.None));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
            memory.Bytes.ShouldBe(0);
            return true;
        }, CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Navigation: Should charge the parts and the slices that an expression holds, and no more (#1817)")]
    [InlineData("{0}[0].k || {0}[0].k || {0}[0].k || {0}[0].k", "{0}[0].k", 0, 4_000)]
    [InlineData("{0}[0].pad BETWEEN {0}[0].pad AND {0}[0].pad", "{0}[0].pad", 64_000, 68_000)]
    [InlineData("{0}[0:4][0:4][0:4][0:4][0:4][0:4][0:4][0:4][0].k", "{0}[0].k", 200_000, 280_000)]
    public async Task Execute_PartsOfLargeValues_ShouldChargeWhatIsHeldAsync(string expression, string single, long atLeast, long atMost)
    {
        // Arrange: every step reads from its own four values of 16 KB.
        await using var engine = CreateEngine("part-peak", 4 * 1024 * 1024);
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await FillAsync(session, 1);

        // Act
        long peak = await PeakAsync(expression);
        long extra = peak - await PeakAsync(single);

        // Assert
        extra.ShouldBeInRange(atLeast, atMost, $"{extra} bytes more, {peak} in all");

        Task<long> PeakAsync(string value) => database.RunAsync(session, async operation =>
        {
            var request = DocumentQueryRequest.FromOql("SELECT RAW " + value.Replace("{0}",
                "(SELECT RAW payload(s) FROM [1, 2, 3, 4] AS s WHERE c.n > 0)", StringComparison.Ordinal) + " FROM items AS c");
            var memory = operation.GetStatementMemory(CancellationToken.None);
            await using (var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, CancellationToken.None))
            {
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { row.GetValue(0).ShouldNotBeNull(); }
            }

            return memory.PeakBytes;
        }, CancellationToken.None).AsTask();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Steps: they count in the work budget beside a subquery")]
    [InlineData("[0:1]")]
    [InlineData(".k")]
    public async Task Execute_StepsBesideASubquery_ShouldConsumeWorkAsync(string step)
    {
        // Arrange: 100 steps for each of 200 values.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new DocumentDatabaseEngineOptions { StatementWorkBudget = 10_000 });
        await fixture.PutAsync("0", "{}");
        string steps = string.Concat(Enumerable.Repeat(step, 100));
        string values = string.Join(",", Enumerable.Range(0, 200));

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(
            "SELECT RAW [EXISTS (SELECT RAW 1 FROM [1] AS y)]" + steps + " FROM items AS c UNNEST [" + values + "] AS x"));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05020");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Navigation: Should let go of the value that a sort key was read from (#1817)")]
    public async Task Evaluate_PartAsSortKey_ShouldReleaseTheRestAsync()
    {
        // Arrange
        const int count = 20;
        var documents = new List<WeakReference>();
        int alive = -1;
        var builder = DocumentDatabaseEngine.CreateBuilder("navigation-release");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, JsonElement>("tracked", value =>
        {
            if (value == count)
            {
                GC.Collect();
                alive = documents.Count(document => document.IsAlive);
            }
            return Track(value);
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("navigation", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await FillAsync(session, count);

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT c.n AS n FROM items AS c ORDER BY tracked(c.n).k DESC",
            cancellationToken: CancellationToken.None);
        var rows = new List<object?>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row.GetValue(0)); }

        // Assert: the last call finds its row and the one before it at most.
        rows.Count.ShouldBe(count);
        rows[0]!.ToString().ShouldBe("20");
        alive.ShouldBeInRange(0, 2);

        [MethodImpl(MethodImplOptions.NoInlining)]
        JsonElement Track(decimal value)
        {
            var document = JsonDocument.Parse("{\"k\":[" + value.ToString(CultureInfo.InvariantCulture) + "],\"pad\":\"" + new string('p', 1000) + "\"}");
            documents.Add(new WeakReference(document));
            return document.RootElement;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Navigation: Should copy a part only when nothing else keeps the whole (#1817)")]
    [InlineData("[d.a, 1][0]", "[1,[2],3]")]
    [InlineData("d.a[0:2][1]", "[2]")]
    [InlineData("d.a[1:][0][0:1]", "[2]")]
    [InlineData("d.a[1]", "{\"a\":[1,[2],3]}")]
    [InlineData("d.a[-2]", "{\"a\":[1,[2],3]}")]
    [InlineData("$list[-1]", "[1,[2]]")]
    [InlineData("[1, [2]][1]", "[1,[2]]")]
    [InlineData("{'k': [2]}.k", "{\"k\":[2]}")]
    public void Evaluate_Part_ShouldBelongToTheSmallestDocument(string expression, string expected)
    {
        // Arrange
        using var document = JsonDocument.Parse("{\"a\":[1,[2],3]}");
        using var list = JsonDocument.Parse("[1,[2]]");
        var query = (OqlSelectExpression)((OqlQueryStatement)new OqlQueryParser().Parse("SELECT RAW " + expression + " FROM items AS d")).OqlExpression;
        var evaluator = new DocumentExpressionEvaluator("d", new Dictionary<string, object?> { ["list"] = list.RootElement });

        // Act
        var part = evaluator.Evaluate(query.Projections[0].Expression, new DocumentEvaluationContext(document.RootElement)).ShouldBeOfType<JsonElement>();

        // Assert
        Owner(ref part).RootElement.GetRawText().ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Navigation: Should copy a part of a subquery that the statement does not keep (#1817)")]
    [InlineData("(SELECT RAW [2, y] FROM [1] AS y WHERE c.n > 0)[0]", "[2,1]")]
    [InlineData("(SELECT RAW [2, y] FROM [1] AS y)[0]", "[[2,1]]")]
    public async Task EvaluateAsync_PartOfASubquery_ShouldBelongToTheSmallestDocumentAsync(string expression, string expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var plan = (await DocumentPlanTestHelper.PlanAsync(fixture.Database, "SELECT RAW " + expression + " FROM items AS c")).ShouldBeOfType<DocumentNestedPlan>();
        var step = plan.Root.ShouldBeOfType<DocumentPlan>().Logical.Query.Projections[0].Expression;
        using var row = JsonDocument.Parse("{\"n\":1}");

        // Act
        string owner = await fixture.Database.RunAsync(fixture.Session, async operation =>
        {
            using var nested = new DocumentNestedExecutionContext(fixture.Database, operation, plan.Queries, null, CancellationToken.None);
            var evaluator = new DocumentExpressionEvaluator("c", null, CancellationToken.None, operation: operation, nested: nested);
            var part = (await evaluator.EvaluateAsync(step, new DocumentEvaluationContext(row.RootElement), null, nested)).ShouldBeOfType<JsonElement>();
            return Owner(ref part).RootElement.GetRawText();
        }, CancellationToken.None);

        // Assert
        owner.ShouldBe(expected);
    }

    // The document that a value belongs to, and that lives as long as the value.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_parent")]
    private static extern ref JsonDocument Owner(ref JsonElement value);

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("0000", first);
        await fixture.PutAsync("0001", second);
        await fixture.PutAsync("0002", third);
        return fixture;
    }

    // Reads the value alone, and once more beside a subquery, which another evaluator runs. A missing value leaves an
    // empty object.
    private static async Task<(string Value, string Beside)> ReadAsync(DocumentAccessFixture fixture, string expression)
    {
        using var values = JsonDocument.Parse("{\"p\":1,\"list\":[\"p\",\"q\"],\"object\":{\"list\":[4,5,6]}}");
        var parameters = values.RootElement.EnumerateObject().ToDictionary(value => value.Name, value => (object?)value.Value);
        parameters["p"] = 1m;
        string value = (await fixture.RowsAsync("SELECT RAW {'v': " + expression + "} FROM items AS c WHERE c.n = 1", parameters)).ShouldHaveSingleItem();
        string beside = (await fixture.RowsAsync("SELECT RAW [{'v': " + expression + "}, (SELECT RAW c.n FROM [1] AS y)[0]] FROM items AS c WHERE c.n = 1", parameters))
            .ShouldHaveSingleItem();
        beside.ShouldEndWith(",1]");
        return (value, beside[1..^3]);
    }

    private static async Task<string?> OutcomeAsync(DocumentAccessFixture fixture, string statement)
    {
        try
        {
            await fixture.ExecuteAsync(statement);
            return null;
        }
        catch (DatabaseException error)
        {
            return error.Message;
        }
    }

    // The value of payload is an object of more than 16 KB whose member k is a string of its own.
    private static DocumentDatabaseEngine CreateEngine(string name, int budget)
    {
        var builder = DocumentDatabaseEngine.CreateBuilder(name);
        builder.Options.StatementMemoryBudget = budget;
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, JsonElement>("payload", value =>
        {
            using var json = JsonDocument.Parse("{\"k\":\"" + value.ToString(CultureInfo.InvariantCulture) + "\",\"pad\":\"" + new string('p', 16_000) + "\"}");
            return json.RootElement.Clone();
        }));
        return builder.Build();
    }

    private static async Task FillAsync(DocumentDatabaseSession session, int count)
    {
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        for (int i = 1; i <= count; i++)
        {
            await items.PutAsync(session, i.ToString("D4", CultureInfo.InvariantCulture), Encoding.UTF8.GetBytes("{\"n\":" + i + "}"),
                cancellationToken: CancellationToken.None);
        }
    }
}
