using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentMovingWindowTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Moving native transitions match a brute-force fold with linear work")]
    [InlineData("COUNT(*)")]
    [InlineData("COUNT(r.v)")]
    [InlineData("SUM(r.v)")]
    [InlineData("AVG(r.v)")]
    [InlineData("MIN(r.v)")]
    [InlineData("MAX(r.v)")]
    [InlineData("MIN(DISTINCT r.v)")]
    [InlineData("MAX(DISTINCT r.v)")]
    [InlineData("BOOL_AND(r.v > 0)")]
    [InlineData("BOOL_OR(r.v > 0)")]
    [InlineData("EVERY(r.v > 0)")]
    [InlineData("STDDEV(r.v)")]
    [InlineData("VARIANCE(r.v)")]
    [InlineData("RATIO_TO_REPORT(r.v)")]
    public async Task Execute_MovingAggregate_ShouldMatchReferenceWithLinearWorkAsync(string call)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("moving-work", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string name = call[..call.IndexOf('(')];
        var cases = from size in new[] { 72, 192 }
                    from frameUnit in new[] { "ROWS", "RANGE", "GROUPS" }
                    select (size, frameUnit);
        foreach (var (count, unit) in cases)
        {
            int distance = count / 9;
            string source = "[" + string.Join(",", Enumerable.Range(0, count).Select(i => $"{{k:{i / 3},v:{i % 7 - 3}}}")) + "]";
            string query = $"SELECT {call} OVER (ORDER BY r.k {unit} BETWEEN {distance} PRECEDING AND {distance} FOLLOWING EXCLUDE TIES) AS n FROM {source} AS r";
            var work = new Dictionary<DocumentWindowCharge, int>();
            database.SkipWindowCharge = charge =>
            {
                work[charge] = work.GetValueOrDefault(charge) + 1;
                return false;
            };
            try
            {
                // Act
                var rows = await DocumentSubqueryTests.RowsAsync(session, query);

                // Assert. Candidate membership uses just distance and peer equality.
                rows.Count.ShouldBe(count);
                for (int current = 0; current < count; current++)
                {
                    var members = Enumerable.Range(0, count)
                        .Where(i => (unit == "ROWS" ? Math.Abs(i - current) : Math.Abs(i / 3 - current / 3)) <= distance &&
                            (i / 3 != current / 3 || i == current))
                        .Select(i => (decimal)(i % 7 - 3)).ToArray();
                    decimal sum = members.Sum();
                    decimal variance = (members.Sum(n => n * n) * members.Length - sum * sum) / (members.Length * (members.Length - 1));
                    if (name == "STDDEV")
                    {
                        Math.Abs(rows[current].GetDouble(0) - Math.Sqrt((double)variance)).ShouldBeLessThan(1e-13);
                        continue;
                    }
                    object? expected = name switch
                    {
                        "COUNT" => (long)members.Length, "SUM" => sum, "AVG" => sum / members.Length,
                        "MIN" => members.Min(), "MAX" => members.Max(), "VARIANCE" => variance,
                        "BOOL_AND" or "EVERY" => members.All(n => n > 0), "BOOL_OR" => members.Any(n => n > 0),
                        "RATIO_TO_REPORT" => sum == 0m ? null : (current % 7 - 3) / sum,
                        _ => throw new InvalidOperationException(call),
                    };
                    rows[current].GetValue(0).ShouldBe(expected, call);
                }
                if (name is "MIN" or "MAX" || call == "COUNT(*)") { work[DocumentWindowCharge.FrameVisit].ShouldBe(work[DocumentWindowCharge.Transition]); }
                else { work[DocumentWindowCharge.FrameVisit].ShouldBe(count); }
                work[DocumentWindowCharge.Transition].ShouldBeInRange(count, 3 * count);
                work[DocumentWindowCharge.InverseTransition].ShouldBeInRange(1, 3 * count);
                int boundaryMoves = work.GetValueOrDefault(DocumentWindowCharge.BoundaryMove);
                if (unit == "ROWS") { boundaryMoves.ShouldBe(0); }
                else if (unit == "GROUPS") { boundaryMoves.ShouldBe(count - 1); }
                else { boundaryMoves.ShouldBeInRange(1, 12 * count); }
                int comparisons = work.GetValueOrDefault(DocumentWindowCharge.QueueComparison);
                if (name is "MIN" or "MAX") { comparisons.ShouldBeInRange(1, 8 * count); }
                else { comparisons.ShouldBe(0); }
            }
            finally { database.SkipWindowCharge = null; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Decimal window sums preserve sequential rounding, scale and signed zero")]
    [InlineData("0.000,1.00,-1,3.50,0,-1.5,-2.0,2.00,0.000,0")]
    [InlineData("1,-1,-2,2,0,0,-1,1,0,-0.00")]
    [InlineData("79228162514264337593543950330,0.1,-79228162514264337593543950330,2,-2")]
    public async Task Execute_DecimalFrames_ShouldPreserveReplayBitsAsync(string numbers)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("moving-decimal", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string[] literals = numbers.Split(',');
        string source = "[" + string.Join(",", literals.Select((number, i) => $"{{id:{i},v:{number}}}")) + "]";
        string query = $"SELECT SUM(r.v) OVER w AS s,AVG(r.v) OVER w AS a FROM {source} AS r WINDOW w AS (ORDER BY r.id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW)";
        int hits = 0;
        var normal = await DocumentSubqueryTests.RowsAsync(session, query);

        // Act
        database.SkipWindowCharge = charge =>
        {
            if (charge != DocumentWindowCharge.ForceRestart) { return false; }
            hits++;
            return true;
        };
        try
        {
            var restart = await DocumentSubqueryTests.RowsAsync(session, query);

            // Assert
            hits.ShouldBeGreaterThan(0);
            normal.Count.ShouldBe(literals.Length);
            for (int i = 0; i < normal.Count; i++)
            {
                for (int column = 0; column < 2; column++)
                {
                    decimal actual = normal[i].GetValue(column).ShouldBeOfType<decimal>();
                    decimal reference = restart[i].GetValue(column).ShouldBeOfType<decimal>();
                    decimal.GetBits(actual).ShouldBe(decimal.GetBits(reference));
                }
            }
        }
        finally { database.SkipWindowCharge = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Moving sums preserve ordinary failures and skip unused arguments")]
    [InlineData("[{i:1,v:'bad'},{i:2,v:2}]", "1 FOLLOWING AND 1 FOLLOWING", null)]
    [InlineData("[{i:1,v:'bad'},{i:2,v:2}]", "CURRENT ROW AND 1 FOLLOWING", "CD02008")]
    [InlineData("[{i:1,v:79228162514264337593543950335},{i:2,v:1},{i:3,v:'bad'}]", "CURRENT ROW AND 2 FOLLOWING", "CD02007")]
    public async Task Execute_UnsafeInputs_ShouldKeepOrderedAdmissionAsync(string source, string bounds, string? code)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("moving-admission", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string query = $"SELECT SUM(r.v) OVER (ORDER BY r.i ROWS BETWEEN {bounds}) AS n FROM {source} AS r";
        foreach (bool force in new[] { false, true })
        {
            int hits = 0;
            database.SkipWindowCharge = charge =>
            {
                if (charge != DocumentWindowCharge.ForceRestart) { return false; }
                hits++;
                return force;
            };
            try
            {
                // Act / Assert
                if (code is null)
                {
                    var rows = await DocumentSubqueryTests.RowsAsync(session, query);
                    rows.Select(row => row.GetValue(0)).ShouldBe(new object?[] { 2m, null });
                }
                else
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () => await DocumentSubqueryTests.RowsAsync(session, query));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
                }
                hits.ShouldBeGreaterThan(0);
            }
            finally { database.SkipWindowCharge = null; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Mixed JSON extrema preserve tied representations and ordinary ordering")]
    public async Task Execute_MixedExtrema_ShouldKeepFirstEqualRepresentationAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("moving-extrema", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT MIN(r.v) OVER w AS a,MAX(r.v) OVER w AS b FROM " +
            "[{i:1,v:false},{i:2,v:1.0},{i:3,v:1.00},{i:4,v:'x'},{i:5,v:[1.0]},{i:6,v:[1.00]}," +
            "{i:7,v:{b:1,a:2}},{i:8,v:{a:2,b:1}},{i:9,v:NULL},{i:10},{i:11,v:true}] AS r " +
            "WINDOW w AS (ORDER BY r.i ROWS BETWEEN 2 PRECEDING AND 1 FOLLOWING EXCLUDE CURRENT ROW)";
        var normal = await DocumentSubqueryTests.RowsAsync(session, query);
        int hits = 0;
        database.SkipWindowCharge = charge =>
        {
            if (charge != DocumentWindowCharge.ForceRestart) { return false; }
            hits++;
            return true;
        };
        try
        {
            // Act
            var restart = await DocumentSubqueryTests.RowsAsync(session, query);

            // Assert
            hits.ShouldBeGreaterThan(0);
            normal.Count.ShouldBe(11);
            for (int i = 0; i < normal.Count; i++)
            {
                for (int column = 0; column < 2; column++)
                {
                    var expected = restart[i].GetValue(column);
                    var actual = normal[i].GetValue(column);
                    if (expected is JsonElement json) { actual.ShouldBeOfType<JsonElement>().GetRawText().ShouldBe(json.GetRawText()); }
                    else if (expected is decimal number) { decimal.GetBits(actual.ShouldBeOfType<decimal>()).ShouldBe(decimal.GetBits(number)); }
                    else { actual.ShouldBe(expected); }
                }
            }
        }
        finally { database.SkipWindowCharge = null; }
    }
}
