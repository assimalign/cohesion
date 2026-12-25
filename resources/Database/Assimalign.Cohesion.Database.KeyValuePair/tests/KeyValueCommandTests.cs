using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

using static KeyValueTestHarness;

/// <summary>
/// The command grammar (docs/COMMANDS.md) — the corpus that makes the grammar a
/// contract: every supported form executes end-to-end through the session's
/// internal command entry (the one the wire server calls), and every violation
/// fails as a parse error.
/// </summary>
public class KeyValueCommandTests
{
    private static Dictionary<string, object?> Parameters(params (string Name, object? Value)[] values)
    {
        var parameters = new Dictionary<string, object?>();

        foreach (var (name, value) in values)
        {
            parameters[name] = value;
        }

        return parameters;
    }

    private static async Task<List<object?[]>> MaterializeAsync(DatabaseResult result)
    {
        var rows = new List<object?[]>();
        result.Diagnostics.ShouldBeEmpty();
        var set = (DatabaseResultSet)result;

        await using (set)
        {
            await foreach (DatabaseRow row in set.GetRowsAsync(TestTimeout.Token()))
            {
                var values = new object?[row.FieldCount];
                for (int ordinal = 0; ordinal < row.FieldCount; ordinal++)
                {
                    values[ordinal] = row.GetValue(ordinal);
                }

                rows.Add(values);
            }
        }

        return rows;
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: PUT then GET round-trips through the text seam")]
    public async Task Execute_PutThenGet_ShouldRoundTrip()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();

        // Act
        var putResult = await session.ExecuteCommandTextAsync("PUT @k @v", Parameters(("k", Bytes("user:1")), ("v", Bytes("ada"))), TestTimeout.Token());
        var putRows = await MaterializeAsync(putResult);

        var getRows = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("GET @k", Parameters(("k", Bytes("user:1"))), TestTimeout.Token()));

        // Assert: PUT reports [applied, etag]; GET reports [key, value, etag].
        putRows.ShouldHaveSingleItem();
        putRows[0][0].ShouldBe(true);
        long etag = putRows[0][1].ShouldBeOfType<long>();

        getRows.ShouldHaveSingleItem();
        getRows[0][0].ShouldBe(Bytes("user:1"));
        getRows[0][1].ShouldBe(Bytes("ada"));
        getRows[0][2].ShouldBe(etag);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: Keywords are case-insensitive")]
    public async Task Execute_LowercaseVerbs_ShouldParse()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();

        // Act
        await session.ExecuteCommandTextAsync("put @k @v", Parameters(("k", Bytes("k")), ("v", Bytes("v"))), TestTimeout.Token());
        var rows = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("exists @k", Parameters(("k", Bytes("k"))), TestTimeout.Token()));

        // Assert
        rows.ShouldHaveSingleItem()[0].ShouldBe(true);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: PUT IF ABSENT and PUT IF @etag express the conditional writes")]
    public async Task Execute_ConditionalPuts_ShouldHonorConditions()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();

        var first = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("PUT @k @v IF ABSENT", Parameters(("k", Bytes("k")), ("v", Bytes("v1"))), TestTimeout.Token()));
        long etag = (long)first[0][1]!;

        // Act: a second IF ABSENT misses; a CAS on the current etag applies.
        var absentMiss = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("PUT @k @v IF ABSENT", Parameters(("k", Bytes("k")), ("v", Bytes("v2"))), TestTimeout.Token()));
        var swap = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("PUT @k @v IF @etag", Parameters(("k", Bytes("k")), ("v", Bytes("v3")), ("etag", etag)), TestTimeout.Token()));

        // Assert
        first[0][0].ShouldBe(true);
        absentMiss[0][0].ShouldBe(false);
        absentMiss[0][1].ShouldBe(etag);
        swap[0][0].ShouldBe(true);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: DELETE reports its affected count and honors IF @etag")]
    public async Task Execute_Delete_ShouldReportAffectedCount()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        var put = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("PUT @k @v", Parameters(("k", Bytes("k")), ("v", Bytes("v"))), TestTimeout.Token()));
        long etag = (long)put[0][1]!;

        // Act / Assert: stale etag deletes nothing; the current one deletes.
        var staleDelete = await session.ExecuteCommandTextAsync("DELETE @k IF @etag", Parameters(("k", Bytes("k")), ("etag", etag + 1000)), TestTimeout.Token());
        staleDelete.AffectedCount.ShouldBe(0);
        staleDelete.Diagnostics.ShouldBeEmpty();

        var delete = await session.ExecuteCommandTextAsync("DELETE @k IF @etag", Parameters(("k", Bytes("k")), ("etag", etag)), TestTimeout.Token());
        delete.AffectedCount.ShouldBe(1);
        delete.Diagnostics.ShouldBeEmpty();

        var missingDelete = await session.ExecuteCommandTextAsync("DELETE @k", Parameters(("k", Bytes("k"))), TestTimeout.Token());
        missingDelete.AffectedCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: WRITE applies its puts and deletes together or not at all")]
    public async Task Execute_Write_ShouldApplyTogether()
    {
        // Arrange: a parameter may have the name of a verb.
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        var parameters = Parameters(("put", Bytes("new")), ("delete", Bytes("value")), ("old", Bytes("old")), ("etag", 0L));
        long etag = (long)(await MaterializeAsync(await session.ExecuteCommandTextAsync("PUT @old @delete", parameters, TestTimeout.Token())))[0][1]!;

        // Act
        var missed = await session.ExecuteCommandTextAsync("WRITE PUT @put @delete IF ABSENT DELETE @old IF @etag", parameters, TestTimeout.Token());
        parameters["etag"] = etag;
        var applied = await session.ExecuteCommandTextAsync("write\r\n  delete @old if @etag\r\n  put @put @delete if absent", parameters, TestTimeout.Token());

        // Assert
        missed.AffectedCount.ShouldBe(0);
        (await MaterializeAsync(missed)).ShouldBe([[false, null], [false, etag]]);
        applied.AffectedCount.ShouldBe(2);
        long written = (await database.GetAsync(session, Bytes("new"), TestTimeout.Token()))!.Value.ETag;
        (await MaterializeAsync(applied)).ShouldBe([[true, null], [true, written]]);
        (await database.ExistsAsync(session, Bytes("old"), TestTimeout.Token())).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: WRITE fails as a parse error for anything but puts and deletes of different keys")]
    [InlineData("WRITE", "CV00020")]
    [InlineData("WRITE @k @v", "CV00020")]
    [InlineData("WRITE GET @k", "CV00020")]
    [InlineData("WRITE PUT @k PUT @w @v", "CV00005")]
    [InlineData("WRITE PUT @k @v GET @w", "CV00006")]
    [InlineData("WRITE DELETE @k IF", "CV00007")]
    [InlineData("WRITE PUT @k @v IF @v", "CV02013")]
    [InlineData("WRITE PUT @k @v DELETE @k", "CV00004")]
    [InlineData("WRITE PUT @w @v DELETE @unbound", "CV01017")]
    public async Task Execute_InvalidWrite_ShouldChangeNothing(string command, string code)
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        var parameters = Parameters(("k", Bytes("k")), ("w", Bytes("w")), ("v", Bytes("v")));

        // Act
        var failure = await Should.ThrowAsync<DatabaseParseException>(async () =>
            await session.ExecuteCommandTextAsync(command, parameters, TestTimeout.Token()));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        (await MaterializeAsync(await session.ExecuteCommandTextAsync("SCAN", null, TestTimeout.Token()))).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: SCAN supports FROM/TO, PREFIX, and LIMIT clauses")]
    public async Task Execute_ScanClauses_ShouldBoundTheScan()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();

        foreach (string key in new[] { "a:1", "a:2", "b:1", "b:2", "c:1" })
        {
            await session.ExecuteCommandTextAsync("PUT @k @v", Parameters(("k", Bytes(key)), ("v", Bytes("v"))), TestTimeout.Token());
        }

        // Act
        var range = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("SCAN FROM @s TO @e", Parameters(("s", Bytes("a:2")), ("e", Bytes("b:2"))), TestTimeout.Token()));
        var prefixed = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("SCAN PREFIX @p", Parameters(("p", Bytes("b:"))), TestTimeout.Token()));
        var limited = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("SCAN LIMIT 2", null, TestTimeout.Token()));
        var limitedByParameter = await MaterializeAsync(
            await session.ExecuteCommandTextAsync("SCAN LIMIT @n", Parameters(("n", 3)), TestTimeout.Token()));

        // Assert
        range.Count.ShouldBe(2); // a:2, b:1 — start inclusive, end exclusive.
        prefixed.Count.ShouldBe(2);
        limited.Count.ShouldBe(2);
        limitedByParameter.Count.ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: Empty SCAN operands mean absent bounds (#1088)")]
    [InlineData("SCAN FROM @empty TO @empty PREFIX @empty", false)]
    [InlineData("SCAN TO @empty", false)]
    [InlineData("SCAN PREFIX @p FROM @empty TO @empty", true)]
    public async Task Execute_EmptyScanBounds_ShouldMatchUnboundedOrPrefix(string command, bool prefix)
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        foreach (string key in new[] { "a:1", "b:1", "b:2", "c:1" })
        {
            await database.PutAsync(session, Bytes(key), Bytes("v"), cancellationToken: TestTimeout.Token());
        }

        // Act
        var rows = await MaterializeAsync(await session.ExecuteCommandTextAsync(command,
            Parameters(("empty", Array.Empty<byte>()), ("p", Bytes("b:"))), TestTimeout.Token()));

        // Assert
        rows.Select(row => Text((byte[])row[0]!)).ShouldBe(prefix ? ["b:1", "b:2"] : new[] { "a:1", "b:1", "b:2", "c:1" });
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: Empty SCAN operands still count as clauses and null fails parsing (#1088)")]
    [InlineData("SCAN FROM @empty FROM @p", false, "CV00010")]
    [InlineData("SCAN TO @empty TO @p", false, "CV00010")]
    [InlineData("SCAN PREFIX @empty PREFIX @p", false, "CV00010")]
    [InlineData("SCAN TO @empty", true, "CV02012")]
    public async Task Execute_RepeatedOrNullScanOperand_ShouldRetainParseFailure(string command, bool nullOperand, string code)
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();

        // Act
        var failure = await Should.ThrowAsync<DatabaseParseException>(async () => await session.ExecuteCommandTextAsync(command,
            Parameters(("empty", nullOperand ? null : Array.Empty<byte>()), ("p", Bytes("b:"))), TestTimeout.Token()));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: Grammar violations fail as parse errors")]
    [InlineData("FETCH @k")]
    [InlineData("GET")]
    [InlineData("GET @k extra")]
    [InlineData("GET k")]
    [InlineData("PUT @k")]
    [InlineData("PUT @k @v WHEN ABSENT")]
    [InlineData("DELETE @k IF")]
    [InlineData("SCAN SIDEWAYS @k")]
    [InlineData("SCAN LIMIT -1")]
    [InlineData("SCAN LIMIT 2 LIMIT 3")]
    public async Task Execute_GrammarViolation_ShouldThrowParseException(string command)
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        var parameters = Parameters(("k", Bytes("k")), ("v", Bytes("v")));

        // Act / Assert
        await Should.ThrowAsync<DatabaseParseException>(async () =>
            await session.ExecuteCommandTextAsync(command, parameters, TestTimeout.Token()));
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: A missing parameter binding fails as a parse error")]
    public async Task Execute_MissingParameter_ShouldThrowParseException()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();

        // Act / Assert
        var failure = await Should.ThrowAsync<DatabaseParseException>(async () =>
            await session.ExecuteCommandTextAsync("GET @unbound", null, TestTimeout.Token()));

        failure.Message.ShouldContain("unbound");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Commands: A wrongly-typed operand fails as a parse error")]
    public async Task Execute_WrongOperandType_ShouldThrowParseException()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();

        // Act / Assert: keys are byte[] operands, not strings.
        await Should.ThrowAsync<DatabaseParseException>(async () =>
            await session.ExecuteCommandTextAsync("GET @k", Parameters(("k", "not-bytes")), TestTimeout.Token()));
    }
}
