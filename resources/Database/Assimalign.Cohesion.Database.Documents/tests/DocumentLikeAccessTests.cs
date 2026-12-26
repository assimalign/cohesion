using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A LIKE whose pattern begins with a text reads the ids or the index entries that start with this text and
/// no other documents.
/// </summary>
public sealed class DocumentLikeAccessTests
{
    // The number makes every statement read its documents. The ids alone need none of them.
    private const string query = "SELECT META(d).id AS id, d.n FROM items d WHERE ";

    private static readonly Dictionary<string, object?> _parameters = new()
    {
        ["start"] = "ab%", ["escape"] = "!", ["escaped"] = "a!%%", ["long"] = "xy", ["number"] = 2, ["nothing"] = null,
    };

    [Theory(DisplayName = "Cohesion Test [Documents] - LIKE access: a pattern that begins with a text limits the ids")]
    [InlineData("META(d).id LIKE 'ab%'", "scan in >='ab' <'ac'", 3)]
    [InlineData("META().id LIKE $start", "scan in >='ab' <'ac'", 3)]
    [InlineData("META(d).id LIKE 'ab_'", "scan in >='ab' <'ac'", 3)]
    [InlineData("META(d).id LIKE 'a%c'", "scan in >='a' <'b'", 5)]
    [InlineData("META(d).id LIKE 'ab'", "scan in >='ab' <='ab'", 1)]
    [InlineData("META(d).id LIKE ''", "scan in >='' <=''", 0)]
    [InlineData("META(d).id LIKE 'a\\%%'", "scan in >='a%' <'a&'", 1)]
    [InlineData("META(d).id LIKE 'a!%%' ESCAPE '!'", "scan in >='a%' <'a&'", 1)]
    [InlineData("META(d).id LIKE $escaped ESCAPE $escape", "scan in >='a%' <'a&'", 1)]
    [InlineData("META(d).id LIKE 'a\\%' ESCAPE ''", "scan in >='a\\' <'a]'", 0)]
    [InlineData("META(d).id LIKE 'a%' AND META(d).id >= 'ab' AND d.n < 9", "scan in >='ab' <'b'", 3)]
    [InlineData("META(d).id LIKE 'a%' AND META(d).id LIKE 'ab%'", "scan in >='ab' <'ac'", 3)]
    [InlineData("META(d).id LIKE 'b%' AND META(d).id LIKE 'a%'", "scan in >='b' <'b'", 0)]
    [InlineData("META(d).id IN ('a', 'ab', 'abc', 'b') AND META(d).id LIKE 'ab%'", "ids ab,abc", 2)]
    [InlineData("META(d).id LIKE '%'", "scan", 6)]
    [InlineData("META(d).id LIKE '_b%'", "scan", 6)]
    [InlineData("META(d).id NOT LIKE 'ab%'", "scan", 6)]
    [InlineData("NOT (META(d).id LIKE 'ab%')", "scan", 6)]
    [InlineData("META(d).id LIKE d.pattern", "scan", 6)]
    [InlineData("META(d).id LIKE $number", "scan", 6)]
    [InlineData("META(d).id LIKE 'ab%' ESCAPE $nothing", "scan", 6)]
    [InlineData("'ab' LIKE META(d).id", "scan", 6)]
    public async Task Execute_LikeOnTheId_ShouldReadOnlyItsRangeAsync(string predicate, string access, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync($"{query}({predicate}) OR FALSE", _parameters);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(6);

        // Act
        var rows = await fixture.RowsAsync(query + predicate, _parameters);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(query + predicate, _parameters)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - LIKE access: a pattern that begins with a text searches an index")]
    [InlineData("d.s LIKE 'ab%'", "by_s: >='ab' <'ac'", 3)]
    [InlineData("d.s LIKE $start", "by_s: >='ab' <'ac'", 3)]
    [InlineData("d.s LIKE 'ab%d'", "by_s: >='ab' <'ac'", 3)]
    [InlineData("d.s LIKE 'abc'", "by_s: ='abc'", 1)]
    [InlineData("d.s LIKE 'a%' AND d.s < 'abc'", "by_s: >='a' <'abc'", 3)]
    [InlineData("d.k = 1 AND d.t LIKE 'ab%'", "by_k_t: =1 >='ab' <'ac'", 2)]
    [InlineData("d.t LIKE 'ab%' AND d.k = 1 AND d.n > 0", "by_k_t: =1 >='ab' <'ac'", 2)]
    [InlineData("d.k = 0 AND d.t LIKE 'abc'", "by_k_t: =0 ='abc'", 1)]
    [InlineData("ANY x IN d.tags SATISFIES x LIKE 'ab%' END", "by_tag: >='ab' <'ac'", 3)]
    [InlineData("d.s LIKE '%b'", "scan", 6)]
    [InlineData("d.s NOT LIKE 'ab%'", "scan", 6)]
    [InlineData("d.s LIKE 'ab%' OR d.n = 100", "scan", 6)]
    [InlineData("d.s LIKE d.t", "scan", 6)]
    [InlineData("d.s LIKE CASE WHEN d.n > 0 THEN 'ab%' ELSE 'zz%' END", "scan", 6)]
    [InlineData("d.s LIKE 'a' || SUBSTR(d.t, 0, 1)", "scan", 6)]
    public async Task Execute_LikeOnAnIndexedField_ShouldReadOnlyItsEntriesAsync(string predicate, string access, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_s ON items (s)");
        await fixture.ExecuteAsync("CREATE INDEX by_k_t ON items (k, t)");
        await fixture.ExecuteAsync("CREATE INDEX by_tag ON items (DISTINCT ARRAY x FOR x IN tags END)");
        var expected = await fixture.RowsAsync($"{query}({predicate}) OR FALSE", _parameters);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(6);

        // Act
        var rows = await fixture.RowsAsync(query + predicate, _parameters);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(query + predicate, _parameters)).ShouldBe(access);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - LIKE access: a range and an index find what the complete collection has, for every kind of character")]
    public async Task Execute_CharactersAtEveryBoundary_ShouldMatchTheCompleteReadAsync()
    {
        // Arrange: the last scalar of one and of two units, both sides of the surrogates and the replacement character.
        string[] letters = ["a", "b", "%", "_", "\\", "\u00FF", "\u0100", "\uD7FF", "\U00010000", "\U0001F600", "\U0010FFFF", "\uE000",
            "\uFFFC", "\uFFFD", "\uFFFE", "\uFFFF"];
        var random = new Random(1528);
        string Text(int length) => string.Concat(Enumerable.Range(0, length).Select(_ => letters[random.Next(letters.Length)]));
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        var texts = letters.Concat(letters.SelectMany(first => letters.Select(second => first + second)))
            .Concat(Enumerable.Range(0, 200).Select(_ => Text(3))).Distinct(StringComparer.Ordinal).ToArray();
        await using (var transaction = await fixture.Session.BeginTransactionAsync())
        {
            foreach (string text in texts) { await fixture.PutAsync(text, $"{{\"s\":\"{JsonEncodedText.Encode(text)}\"}}"); }
            await transaction.CommitAsync();
        }
        await fixture.ExecuteAsync("CREATE INDEX by_s ON items (s)");
        int matches = 0;

        for (int i = 0; i < 300; i++)
        {
            string pattern = i < letters.Length ? letters[i] + "%" : Text(random.Next(1, 3)) + (random.Next(4) == 0 ? "" : "%");
            var parameters = new Dictionary<string, object?> { ["p"] = pattern };
            string because = string.Join(' ', pattern.Select(unit => ((int)unit).ToString("X4", CultureInfo.InvariantCulture)));
            // A pattern that ends in its escape character is an error in every form.
            string escape = pattern.Contains('\\') ? " ESCAPE ''" : "";
            var expected = await fixture.RowsAsync($"{query}(d.s LIKE $p{escape}) OR FALSE", parameters);

            // Act
            var ids = await fixture.RowsAsync($"{query}META(d).id LIKE $p{escape}", parameters);
            var entries = await fixture.RowsAsync($"{query}d.s LIKE $p{escape}", parameters);

            // Assert
            ids.ShouldBe(expected, customMessage: because);
            entries.ShouldBe(expected, customMessage: because);
            matches += expected.Count;
        }

        matches.ShouldBeGreaterThan(1000);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - LIKE access: nothing follows the last scalar, so the range stays open")]
    [InlineData("\uFFFF", "scan in >='\uFFFF'")]
    [InlineData("\uFFFF\uFFFF", "scan in >='\uFFFF\uFFFF'")]
    [InlineData("a\uFFFF", "scan in >='a\uFFFF' <'b'")]
    [InlineData("a\uD7FF", "scan in >='a\uD7FF' <'a\U00010000'")]
    [InlineData("a\U0010FFFF", "scan in >='a\U0010FFFF' <'a\uE000'")]
    [InlineData("a\U0001F3FF", "scan in >='a\U0001F3FF' <'a\U0001F400'")]
    [InlineData("a\uFFFDb", "scan in >='a' <'b'")]
    [InlineData("\uFFFD", "scan")]
    public async Task Plan_LastScalarOfThePattern_ShouldEndTheRangeBehindItAsync(string start, string access)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var parameters = new Dictionary<string, object?> { ["p"] = start + "%" };

        // Act
        string chosen = await fixture.AccessAsync(query + "META(d).id LIKE $p", parameters);

        // Assert
        chosen.ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - LIKE access: a pattern that most documents have gives way to any other limit")]
    [InlineData("d.s LIKE 'x%'", "by_s: >='x' <'y'", 1_000)]
    [InlineData("d.s LIKE 'x%' AND d.n >= 400", "by_t: >=400", 600)]
    [InlineData("d.s LIKE 'x%' AND d.n >= 400 AND d.s > 'x0'", "by_s: >'x0' <'y'", 999)]
    [InlineData("d.s LIKE 'x%' AND d.half IN (0, 5)", "by_u: IN(0,5)", 600)]
    [InlineData("d.s LIKE 'x%' AND META(d).id < '0900'", "scan in <'0900'", 900)]
    [InlineData("d.s LIKE 'x9%' AND d.n >= 400", "by_s: >='x9' <'x:'", 111)]
    public async Task Execute_BroadPattern_ShouldReadAnotherLimitAsync(string predicate, string access, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateBroadAsync();
        var expected = await fixture.RowsAsync($"{query}({predicate}) OR FALSE");

        // Act
        var rows = await fixture.RowsAsync(query + predicate);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(query + predicate)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - LIKE access: a short page of a pattern that most documents have reads the collection until it is full")]
    [InlineData("d.s LIKE 'x%' LIMIT 5", "scan", 5)]
    [InlineData("d.s LIKE 'x%' ORDER BY META(d).id DESC LIMIT 5", "scan", 5)]
    [InlineData("d.s LIKE 'x%' AND d.n % 2 = 1 LIMIT 5 OFFSET 2", "scan", 14)]
    [InlineData("d.s LIKE 'x%' LIMIT 600", "by_s: >='x' <'y'", 600)]
    [InlineData("d.s LIKE 'x%' LIMIT 100 OFFSET 200", "by_s: >='x' <'y'", 300)]
    [InlineData("d.s LIKE 'x9%' LIMIT 5", "by_s: >='x9' <'x:'", 5)]
    [InlineData("d.s LIKE 'x%' AND d.s >= 'x' LIMIT 5", "by_s: >='x' <'y'", 5)]
    [InlineData("d.s LIKE 'x%' GROUP BY d.s LIMIT 5", "by_s: >='x' <'y'", 1_000)]
    public async Task Execute_ShortPageOfABroadPattern_ShouldStopEarlyAsync(string rest, string access, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateBroadAsync();
        string select = rest.Contains("GROUP", StringComparison.Ordinal) ? "SELECT RAW d.s FROM items d WHERE " : query;
        var expected = await fixture.RowsAsync(select + rest.Replace("d.s LIKE 'x", "(d.s LIKE 'x", StringComparison.Ordinal).Replace("%'", "%' OR FALSE)", StringComparison.Ordinal));

        // Act
        var rows = await fixture.RowsAsync(select + rest);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(select + rest)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - LIKE access: an invalid pattern is an error when a document reaches it, and never while planning")]
    [InlineData("META(d).id LIKE 'ab\\'")]
    [InlineData("META(d).id LIKE 'ab%' ESCAPE $long")]
    [InlineData("d.s LIKE 'ab\\'")]
    public async Task Execute_InvalidPattern_ShouldFailWhereADocumentReachesItAsync(string predicate)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_s ON items (s)");

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query + predicate, _parameters));
        var skipped = await fixture.RowsAsync(query + "d.n < 0 AND " + predicate, _parameters);

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02013");
        skipped.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - LIKE access: UPDATE and DELETE read and change only the documents of the pattern")]
    public async Task Execute_WriteWithAPattern_ShouldReadOnlyItsDocumentsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_s ON items (s)");

        // Act
        long updated = await fixture.ExecuteAsync("UPDATE items SET n = 50 WHERE s LIKE 'ab%'");
        long updateRead = fixture.Session.LastQueryDocumentsRead;
        long deleted = await fixture.ExecuteAsync("DELETE FROM items WHERE META().id LIKE 'ab%' AND n = 50");
        long deleteRead = fixture.Session.LastQueryDocumentsRead;

        // Assert
        updated.ShouldBe(3);
        updateRead.ShouldBe(3);
        deleted.ShouldBe(3);
        deleteRead.ShouldBe(3);
        (await fixture.RowsAsync("SELECT RAW META(d).id FROM items d")).ShouldBe(["a", "a%", "b"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - LIKE access: EXPLAIN shows the range of the pattern")]
    public async Task Explain_LikeWithAStart_ShouldShowTheRangeAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_s ON items (s)");

        // Act
        var ids = await fixture.ExplainAsync(query + "META(d).id LIKE 'ab%'");
        var seek = await fixture.ExplainAsync(query + "d.s LIKE 'ab%'");

        // Assert
        var scan = ids.Single(node => node.Operator == "KeyRangeScan");
        scan.Detail.ShouldBe("META().id >= 'ab' AND META().id < 'ac'; estimate_kind=exact_ids");
        scan.EstimatedRows.ShouldBe(3);
        var search = seek.Single(node => node.Operator == "IndexSeek");
        search.Index.ShouldBe("by_s");
        search.EstimatedRows.ShouldBe(3);
    }

    // The ids and the texts are the same. The document of the id b has no text to find.
    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        int n = 0;
        foreach (string id in new[] { "a", "a%", "ab", "abc", "abd" })
        {
            await fixture.PutAsync(id, $"{{\"n\":{++n},\"k\":{n % 2},\"s\":\"{id}\",\"t\":\"{id}\",\"tags\":[\"{id}\",\"{id}x\",7],\"pattern\":\"%\"}}");
        }

        await fixture.PutAsync("b", "{\"n\":6,\"k\":1,\"s\":7,\"t\":null}");
        return fixture;
    }

    // Every text begins with an x, and more documents have it than a probe counts.
    private static async Task<DocumentAccessFixture> CreateBroadAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(1_000, i => $"{{\"s\":\"x{i}\",\"n\":{i},\"half\":{i % 10 / 3 * 5}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_s ON items (s)");
        await fixture.ExecuteAsync("CREATE INDEX by_t ON items (n)");
        await fixture.ExecuteAsync("CREATE INDEX by_u ON items (half)");
        return fixture;
    }
}
