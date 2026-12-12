using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlRegexPatternTests
{
    public static IEnumerable<object[]> AdmissionBoundaries()
    {
        yield return [new string(' ', 1020).Insert(0, "(?x)"), new string(' ', 1021).Insert(0, "(?x)")];
        yield return [new string('a', 255), new string('a', 256)];
        yield return [new string('(', 32) + "x" + new string(')', 32), new string('(', 33) + "x" + new string(')', 33)];
        yield return ["a{255}", "a{256}"];
        yield return ["(a{17}){15}", "(a{16}){16}"];
        yield return ["[" + new string('a', 256) + "]", "[" + new string('a', 257) + "]"];
        yield return ["[\u0100-\u01FF]", "[\u0100-\u0200]"];
        // 1 + 229 * (3 + 4 * 10) + 4 * 38 = 10,000 expanded transitions.
        var expansion = "(abcdefghij){229}" + new string('k', 38);
        yield return [expansion, "(" + expansion + ")"];
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - ARE admission accepts each limit and refuses the next unit")]
    [MemberData(nameof(AdmissionBoundaries))]
    public void Compile_LimitAndNextUnit_ShouldAdmitOnlyBoundary(string atLimit, string overLimit)
    {
        // Arrange
        bool reserved = false;

        // Act
        SqlRegexPattern.Compile(atLimit, false, null);
        var failure = Should.Throw<SqlPlanningException>(() =>
            SqlRegexPattern.Compile(overLimit, false, null, reserveBeforeConstruction: _ => reserved = true));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02086");
        reserved.ShouldBeFalse();
    }

    public static IEnumerable<object[]> UnsupportedPatterns()
    {
        yield return [@"(a)\1"];
        yield return [@"(?=x)"];
        yield return [@"(?!x)"];
        yield return [@"(?<=x)"];
        yield return [@"(?<!x)"];
        yield return [@"(?>x)"];
        yield return [@"(?(1)a|b)"];
        yield return [@"(?<a-b>x)"];
        yield return [@"(?i:x)"];
        yield return [@"a(?i)b"];
        yield return [@"(?b)a"];
        yield return [@"***!x"];
        yield return [@"\G"];
        yield return [@"\p{L}"];
        yield return [@"\x20"];
        yield return [@"\u0020"];
        yield return [@"\k<x>"];
        yield return [@"[[:unknown:]]"];
        yield return [@"[[.a.]]"];
        yield return [@"[[=a=]]"];
        yield return [@"[z-a]"];
        yield return [@"[a-b-c]"];
        yield return [@"[\d-a]"];
        yield return [@"a{3,1}"];
        yield return [@"a**"];
        yield return [@"\m+"];
        yield return ["("];
        yield return ["["];
        yield return ["\\"];
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - ARE syntax refuses unsupported constructs before regex construction")]
    [MemberData(nameof(UnsupportedPatterns))]
    public void Compile_UnsupportedSyntax_ShouldReturnPatternDiagnostic(string pattern)
    {
        // Arrange
        bool reserved = false;

        // Act
        var failure = Should.Throw<SqlPlanningException>(() =>
            SqlRegexPattern.Compile(pattern, false, null, reserveBeforeConstruction: _ => reserved = true));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02085");
        reserved.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Untrusted patterns have a bounded, deterministic admission guard")]
    [InlineData(false)]
    [InlineData(true)]
    public void Compile_AdmissionMutant_ShouldBreakNodeLimitGuard(bool skip)
    {
        // Arrange
        string pattern = string.Join('|', Enumerable.Repeat("a", 256));

        // Act
        string? code = null;
        try { SqlRegexPattern.Compile(pattern, false, null, skipAdmissionForTest: skip); }
        catch (SqlPlanningException failure) { code = failure.Diagnostics.ShouldHaveSingleItem().Code; }

        // Assert
        void Guard() => code.ShouldBe("CS02086");
        if (skip) { Should.Throw<ShouldAssertException>(Guard); }
        else { Guard(); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The parsed ARE retains capture and repetition preferences")]
    public void Parse_GroupAndRepetitionKinds_ShouldRetainOriginalPreferences()
    {
        // Arrange
        var parser = new SqlRegexParser("(a)+?(?:b)+", false, false);

        // Act
        var sequence = parser.Parse();

        // Assert
        sequence.Children[0].Lazy.ShouldBeTrue();
        sequence.Children[0].Children[0].Captures.ShouldBeTrue();
        sequence.Children[1].Lazy.ShouldBeFalse();
        sequence.Children[1].Children[0].Captures.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - ARE assertions apply at the original Unicode scalar boundaries")]
    [InlineData(@"\m\m\y𐐀\M\y", "!𐐀!", true)]
    [InlineData(@"\ma", "ba", false)]
    [InlineData(@"a\M", "ab", false)]
    [InlineData(@"\Y", "", true)]
    [InlineData(@"\Y", "a", false)]
    [InlineData(@"a\Yb", "ab", true)]
    [InlineData(@"(?:\m){5}x", "x", true)]
    [InlineData(@"(?m)a$\M", "a\n", true)]
    [InlineData(@"(?w)^\yb", "a\nb", true)]
    [InlineData(@"\A(?:\m|x)+x\Z", "x", true)]
    [InlineData(@"(?p)^[^x]$", "\n", false)]
    [InlineData(@"(?p)^\D$", "\n", true)]
    [InlineData(@"(?m)^\A.$\Z", "\na\n", false)]
    [InlineData(@"(?q).*", "x.*", true)]
    [InlineData(@"***=a+?", "a+?", true)]
    [InlineData("(?x) a # comment\n b", "ab", true)]
    [InlineData("(?x)^a{ 1 # ten\n 0 , 1 2 }$", "aaaaaaaaaaa", true)]
    [InlineData(@"^[\D]$", "7", false)]
    [InlineData(@"^[^\W]$", "雪", true)]
    [InlineData(@"^[a[:digit:]]$", "7", true)]
    [InlineData(@"^[^a[:digit:]]$", "7", false)]
    public void IsMatch_ScalarAssertionsAndOptions_ShouldFollowAre(string pattern, string value, bool expected)
    {
        // Arrange
        var compiled = SqlRegexPattern.Compile(pattern, false, null);

        // Act
        bool matched = compiled.IsMatch(value);

        // Assert
        matched.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SIMILAR translation tracks bracket position and quoted-part alternation")]
    [InlineData("[]%]", "]", "", true)]
    [InlineData("[^]%]", "%", "", false)]
    [InlineData("[é]_", "é_", "😀", true)]
    [InlineData("[é]_", "éx", "😀", false)]
    [InlineData("[😀é]_", "é_", "😀", true)]
    [InlineData("[!]]", "]", "!", true)]
    [InlineData("[[:digit:]%]", "%", "", true)]
    [InlineData("[\\]", "\\", "", true)]
    [InlineData("a!\"b|c!\"d", "acd", "!", true)]
    [InlineData("a!\"b|c!\"d", "c", "!", false)]
    [InlineData("a!", "a", "!", true)]
    [InlineData("a😀%", "a%", "😀", true)]
    public void IsMatch_SimilarEscape_ShouldUseSqlTranslation(string pattern, string value, string escape, bool expected)
    {
        // Arrange
        var compiled = SqlRegexPattern.Compile(pattern, false, escape);

        // Act
        bool matched = compiled.IsMatch(value);

        // Assert
        matched.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SIMILAR refuses a third escape-double-quote separator")]
    public void Compile_ThirdSimilarSeparator_ShouldRefusePattern()
    {
        // Arrange
        const string pattern = "a!\"b!\"c!\"";

        // Act
        var failure = Should.Throw<SqlPlanningException>(() => SqlRegexPattern.Compile(pattern, false, "!"));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02085");
    }
    [Fact(DisplayName = "Cohesion Test [Sql] - ARE syntax and admission refusals locate constant and computed patterns")]
    public async Task Execute_RefusedPatternCorpus_ShouldValidateConstantsBeforeScansAndComputedPatternsPerRowAsync()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE regex_input (s TEXT, p TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO regex_input VALUES ('a', 'a')");
        var cases = UnsupportedPatterns().Select(row => ((string)row[0], "CS02085"))
            .Concat(AdmissionBoundaries().Select(row => ((string)row[1], "CS02086")));

        // Act / Assert
        foreach (var (pattern, code) in cases)
        {
            string literal = "'" + pattern.Replace("'", "''", StringComparison.Ordinal) + "'";
            string sql = "SELECT s ~ " + literal + " FROM regex_input";
            var error = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));
            var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe(code, pattern);
            diagnostic.Start.ShouldBe(sql.IndexOf('~'));
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);

            await SqlPredicateExecutionTests.ExecuteAsync(session, "UPDATE regex_input SET p = " + literal);
            const string dynamicSql = "SELECT s ~ p FROM regex_input";
            var dynamicFailure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, dynamicSql));
            var dynamicDiagnostic = dynamicFailure.Diagnostics.ShouldHaveSingleItem();
            dynamicDiagnostic.Code.ShouldBe(code, pattern);
            dynamicDiagnostic.Start.ShouldBe(dynamicSql.IndexOf('~'));
            session.LastStatementMetrics!.RecordsExamined.ShouldBeGreaterThan(0);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The runtime NFA construction limit produces the SQL complexity refusal")]
    public void Compile_RuntimeAutomatonLimit_ShouldReturnComplexityDiagnostic()
    {
        // Arrange: 7 two-symbol atoms repeated 200 times, with strict anchors.
        const string pattern = "^(abcdefg){200}$";
        bool admitted = false;
        var metrics = new SqlStatementMetrics();
        using var cache = new SqlRegexCache(metrics, 64L * 1024 * 1024, default);

        // Act
        var failure = Should.Throw<SqlPlanningException>(() =>
            SqlRegexPattern.Compile(pattern, false, null, reserveBeforeConstruction: _ => admitted = true));
        var cachedFailure = Should.Throw<SqlPlanningException>(() => cache.Get(pattern, false, null, Collation.Binary));

        // Assert
        admitted.ShouldBeTrue();
        failure.InnerException.ShouldBeOfType<NotSupportedException>();
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02086");
        cachedFailure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02086");
        cache.Count.ShouldBe(0);
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Every scalar regex function admits patterns before reading, or on the first dependent row")]
    [InlineData("regexp_like(s, {0})")]
    [InlineData("regexp_count(s, {0})")]
    [InlineData("regexp_instr(s, {0})")]
    [InlineData("regexp_substr(s, {0})")]
    [InlineData("regexp_replace(s, {0}, '')")]
    public async Task Execute_ScalarRefusalCorpus_ShouldValidateConstantAndRowPatterns(string call)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT, p TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('a', '')");
        var cases = UnsupportedPatterns().Select(row => ((string)row[0], "CS02085"))
            .Concat(AdmissionBoundaries().Select(row => ((string)row[1], "CS02086")))
            .Append(("^(abcdefg){200}$", "CS02086"));

        // Act / Assert
        foreach (var (pattern, code) in cases)
        {
            string literal = "'" + pattern.Replace("'", "''", StringComparison.Ordinal) + "'";
            await SqlPredicateExecutionTests.ExecuteAsync(session, "UPDATE t SET p = " + literal);
            foreach (bool dynamic in new[] { false, true })
            {
                string sql = "SELECT " + call.Replace("{0}", dynamic ? "p" : literal, StringComparison.Ordinal) + " FROM t";
                var error = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code, sql);
                (session.LastStatementMetrics!.RecordsExamined > 0).ShouldBe(dynamic, sql);
                session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Scalar regex adversarial inputs consume deterministic statement work")]
    [InlineData("^(a+)+b$", 4000)]
    [InlineData("(a|aa|aaa|aaaa)+b", 2000)]
    [InlineData("(a?){255}", 8)]
    [InlineData(@"(?:\m|a)*b", 2000)]
    [InlineData("b", 500001)]
    public async Task Execute_ScalarAdversarialPattern_ShouldRecordDeterministicWork(string pattern, int length)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (p TEXT)");
        var parameters = new Dictionary<string, object?> { ["s"] = new string('a', length) };
        await session.ExecuteAsync("INSERT INTO t VALUES (@p)", new Dictionary<string, object?> { ["p"] = pattern }, cancellationToken: CancellationToken.None);
        long required = (length + 1L) * SqlRegexPattern.Compile(pattern, false, null).WorkSize;

        // Act / Assert
        foreach (string call in new[] { "regexp_like(@s,p)", "regexp_count(@s,p)", "regexp_instr(@s,p)", "regexp_substr(@s,p)", "regexp_replace(@s,p,'','g')" })
        {
            bool refusedShape = pattern == @"(?:\m|a)*b" && call != "regexp_like(@s,p)";
            long? previous = null;
            for (int run = 0; run < 2; run++)
            {
                try
                {
                    await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT " + call + " FROM t", parameters, cancellationToken: CancellationToken.None);
                    await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { _ = row.GetValue(0); }
                    refusedShape.ShouldBeFalse();
                    required.ShouldBeLessThanOrEqualTo(SqlRegexCache.WorkLimit);
                }
                catch (DatabaseException failure)
                {
                    if (refusedShape)
                    {
                        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02085");
                        SqlJsonPathExecution.RegexCacheFor(session.LastStatementMetrics!)!.LastWork.ShouldBe(0);
                        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                        continue;
                    }
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05099");
                    SqlJsonPathExecution.RegexCacheFor(session.LastStatementMetrics!)!.LastWork.ShouldBeGreaterThan(SqlRegexCache.WorkLimit);
                }
                var cache = SqlJsonPathExecution.RegexCacheFor(session.LastStatementMetrics!)!;
                cache.LastWork.ShouldBeGreaterThanOrEqualTo(required);
                if (previous.HasValue) { cache.LastWork.ShouldBe(previous.Value); }
                previous = cache.LastWork;
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - REGEXP_COUNT observes cancellation before searching for the next match")]
    public void Evaluate_RegexFunctionCancellation_ShouldInterruptMatchEnumeration()
    {
        // Arrange
        using var source = new CancellationTokenSource();
        var compiled = SqlRegexPattern.Compile("ab|a", false, null, scalarOptions: default(SqlRegexOptions), positions: true);
        int charges = 0;

        // Act
        var failure = Should.Throw<OperationCanceledException>(() =>
            compiled.Evaluate("REGEXP_COUNT", "aaaaa", null, 1, 1, 0, 0, source.Token, work =>
            {
                work.ShouldBeGreaterThan(0);
                charges++;
                source.Cancel();
            }));

        // Assert
        charges.ShouldBe(1);
        failure.CancellationToken.ShouldBe(source.Token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Repeated lookahead and replacement work share the scalar regex budget")]
    [InlineData("regexp_count(s, 'a.*z|a')", 2000)]
    [InlineData("regexp_replace(s, '.', @template, 'g')", 2000)]
    public async Task Execute_RegexFunctionAdditionalWork_ShouldRefuseDeterministically(string expression, int length)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('" + new string('a', length) + "')");
        // Every absent group expands to the empty string. The produced text itself fits.
        var parameters = new Dictionary<string, object?>();
        if (expression.Contains("@template", StringComparison.Ordinal))
        { parameters.Add("template", string.Concat(Enumerable.Repeat(@"\9", 1000))); }
        long? previous = null;

        // Act / Assert
        for (int run = 0; run < 2; run++)
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () =>
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT " + expression + " FROM t", parameters, cancellationToken: CancellationToken.None);
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { _ = row.GetValue(0); }
            });
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05099");
            var cache = SqlJsonPathExecution.RegexCacheFor(session.LastStatementMetrics!)!;
            cache.LastWork.ShouldBeGreaterThan(SqlRegexCache.WorkLimit);
            if (previous.HasValue) { cache.LastWork.ShouldBe(previous.Value); }
            previous = cache.LastWork;
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Adversarial AREs admit deterministic work before matching")]
    [InlineData("^(a+)+b$", 4000, false)]
    [InlineData("(a|aa|aaa|aaaa)+b", 2000, false)]
    [InlineData("(a?){255}", 8, true)]
    [InlineData(@"(?:\m|a)*b", 2000, false)]
    public void Match_AdversarialAdmittedPattern_ShouldChargeExactWork(string pattern, int length, bool expected)
    {
        // Arrange
        using var cache = new SqlRegexCache(new SqlStatementMetrics(), 64L * 1024 * 1024, default);
        var compiled = cache.Get(pattern, false, null, Collation.Binary);
        var input = new string('a', length);

        // Act
        bool result = cache.Match(compiled, input);

        // Assert
        result.ShouldBe(expected);
        cache.LastWork.ShouldBe((length + 1L) * compiled.WorkSize);
        cache.LastWork.ShouldBeLessThanOrEqualTo(SqlRegexCache.WorkLimit);
    }
}
