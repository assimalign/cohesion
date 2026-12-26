using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSpatialNearestDifferentialTests
{
    private const int statements = 16;

    private static readonly string[] _filters =
    [
        "", "", "", "WHERE kind = 3", "WHERE kind <> 3", "WHERE kind < 5", "WHERE kind = 99", "WHERE {g} IS NOT NULL", "WHERE {g} IS NULL",
        "WHERE id < 400", "WHERE id <> 5 AND kind < 8", "WHERE {near}", "WHERE {near} AND kind < 6", "WHERE kind = 3 OR id > 650",
    ];

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should return the rows of the sort for random shapes, filters and pages")]
    [InlineData(false, 1, 64 << 20)]
    [InlineData(false, 2, 64 << 20)]
    [InlineData(false, 3, 160 << 10)]
    [InlineData(true, 4, 64 << 20)]
    [InlineData(true, 5, 64 << 20)]
    [InlineData(true, 6, 160 << 10)]
    public async Task Select_NearestRows_ShouldMatchAnUnindexedTwin(bool geographic, int seed, int budget)
    {
        // Arrange
        var random = new Random(seed);
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("nearest-diff", new() { StatementMemoryBudget = budget, StorageStrategy = storage });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        string type = geographic ? "GEOGRAPHY" : "GEOMETRY(GEOMETRY,0)";
        await BothAsync("CREATE TABLE {0}(id INT PRIMARY KEY, kind INT NOT NULL, g " + type + ")");
        await BothAsync("CREATE INDEX by_kind_{0} ON {0}(kind)" + (seed % 2 == 0 ? " INCLUDE (id, g)" : ""));
        await ExecuteAsync(session, "CREATE INDEX near ON keyed USING SPATIAL(g)" + (geographic ? "" : " WITH (xmin=0,ymin=0,xmax=100,ymax=100)"));
        int next = 1;
        await InsertAsync(geographic ? 2000 : 3000);

        // Act and assert
        int served = await CompareAsync(session);
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        served += await CompareAsync(reader);
        await ExecuteAsync(session, "BEGIN");
        await ChangeAsync();
        await ExecuteAsync(session, "SAVEPOINT mark");
        await ChangeAsync();
        served += await CompareAsync(session);
        await ExecuteAsync(session, "ROLLBACK TO mark");
        served += await CompareAsync(session);
        await ExecuteAsync(session, "COMMIT");
        await InsertAsync(60);
        served += await CompareAsync(session);
        served += await CompareAsync(reader);
        await pin.CommitAsync(CancellationToken.None);
        await BothAsync("DELETE FROM {0} WHERE id % 5 = 0");
        served += await CompareAsync(session);
        await using var reopened = SqlDatabaseEngine.Create("nearest-diff", new() { StatementMemoryBudget = budget, StorageStrategy = storage.CaptureDurableImages() });
        await using var recovered = await (await reopened.OpenDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        served += await CompareAsync(recovered);
        served.ShouldBeGreaterThan(statements, $"seed {seed}");

        async Task BothAsync(string sql)
        {
            foreach (string table in new[] { "plain", "keyed" }) { await ExecuteAsync(session, sql.Replace("{0}", table, StringComparison.Ordinal)); }
        }

        async Task InsertAsync(int count)
        {
            for (int end = next + count; next < end;)
            {
                var values = Enumerable.Range(next, Math.Min(50, end - next)).Select(id => $"({id},{random.Next(10)},{Stored(random, geographic)})");
                next += Math.Min(50, end - next);
                await BothAsync("INSERT INTO {0} VALUES " + string.Join(',', values));
            }
        }

        async Task ChangeAsync()
        {
            for (int i = 0; i < 25; i++)
            {
                int id = random.Next(1, next);
                await BothAsync(random.Next(3) switch
                {
                    0 => $"DELETE FROM {{0}} WHERE id = {id}",
                    1 => $"UPDATE {{0}} SET kind = {random.Next(10)} WHERE id = {id}",
                    _ => $"UPDATE {{0}} SET g = {Stored(random, geographic)} WHERE id = {id}",
                });
            }
        }

        async Task<int> CompareAsync(SqlDatabaseSession connection)
        {
            int used = 0;
            for (int i = 0; i < statements; i++)
            {
                string origin = Point(random, geographic, outside: random.Next(8) == 0);
                string value = (geographic ? "geography" : "geometry") + $" '{origin}'";
                Dictionary<string, object?>? parameters = null;
                if (random.Next(3) == 0)
                {
                    var geometry = DatabaseGeometry.Parse(origin, geographic ? 4326 : 0);
                    parameters = new() { ["o"] = geographic ? DatabaseGeography.Create(geometry) : geometry };
                    value = "@o";
                }
                string distance = random.Next(4) switch { 0 => $"{value} <-> g", 1 => $"ST_Distance(g, {value})", _ => $"g <-> {value}" };
                string filter = _filters[random.Next(_filters.Length)].Replace("{g}", "g", StringComparison.Ordinal)
                    .Replace("{near}", $"ST_DWithin(g, {value}, {(geographic ? 4_000_000 : 30)})", StringComparison.Ordinal);
                string nulls = random.Next(4) switch { 0 => " NULLS LAST", 1 => " ASC NULLS FIRST", _ => "" };
                int limit = random.Next(6) switch { 0 => 0, 1 => 1, 2 => 2, _ => random.Next(3, 16) };
                string page = $" LIMIT {limit}" + (random.Next(3) == 0 ? $" OFFSET {random.Next(6)}" : "");
                string select = random.Next(3) switch
                {
                    0 => $"SELECT id, {distance} AS d FROM {{0}} {filter} ORDER BY d",
                    1 => $"SELECT * FROM {{0}} AS x {filter} ORDER BY {distance}",
                    _ => $"SELECT id FROM {{0}} {filter} ORDER BY {distance}",
                };
                string exact = await ReadAsync(connection, select.Replace("{0}", "plain", StringComparison.Ordinal) + nulls + page, parameters);
                string plain = connection.LastStatementMetrics!.AccessPath;
                string sorted = await ReadAsync(connection, select.Replace("{0}", "keyed", StringComparison.Ordinal) + nulls + ", kind * 0" + page, parameters);
                string indexed = connection.LastStatementMetrics!.AccessPath;
                indexed.ShouldNotStartWith("spatial-nearest", customMessage: select);
                string found = await ReadAsync(connection, select.Replace("{0}", "keyed", StringComparison.Ordinal) + nulls + page, parameters);
                if (connection.LastStatementMetrics!.AccessPath == "spatial-nearest:near") { used++; }
                string message = $"{select}{nulls}{page} at {origin}, seed {seed}, statement {i}, {plain}, {indexed}";
                (found == sorted).ShouldBeTrue($"{message}\nindex\n{found}\nsort\n{sorted}");
                // A seek reads rows at equal distances in the order of its key, a scan in the order of the table.
                if (plain.StartsWith("seek", StringComparison.Ordinal) == indexed.StartsWith("seek", StringComparison.Ordinal))
                { (found == exact).ShouldBeTrue($"{message}\nindex\n{found}\ntwin\n{exact}"); }
            }
            return used;
        }
    }

    private static async Task<string> ReadAsync(SqlDatabaseSession session, string sql, Dictionary<string, object?>? parameters)
    {
        try
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, CancellationToken.None);
            var text = new StringBuilder();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                for (int i = 0; i < row.FieldCount; i++) { text.Append(CultureInfo.InvariantCulture, $"{row.GetValue(i)}|"); }
                text.Append(' ');
            }
            return text.ToString();
        }
        catch (DatabaseException failure) { return string.Join(',', failure.Diagnostics.Select(diagnostic => diagnostic.Code)); }
    }

    private static string Stored(Random random, bool geographic)
    {
        // An exact distance to an area on the globe takes almost a millisecond.
        int kind = random.Next(100);
        if (geographic && kind is > 60 and < 93 && random.Next(5) != 0) { kind = 50; }
        if (kind < 5) { return "NULL"; }
        if (kind < 9) { return "'" + new[] { "POINT EMPTY", "POLYGON EMPTY", "GEOMETRYCOLLECTION EMPTY" }[random.Next(3)] + "'"; }
        bool outside = random.Next(10) == 0;
        string shape = kind switch
        {
            < 60 => Point(random, geographic, outside),
            < 70 => $"LINESTRING({Position(random, geographic, outside)},{Position(random, geographic, false)})",
            < 85 => Box(random, geographic, outside),
            < 93 => $"MULTIPOINT(({Position(random, geographic, outside)}),({Position(random, geographic, false)}))",
            _ => $"GEOMETRYCOLLECTION({Point(random, geographic, outside)},{Box(random, geographic, false)})",
        };
        return "'" + shape + "'";
    }

    private static string Point(Random random, bool geographic, bool outside) => $"POINT({Position(random, geographic, outside)})";

    // Whole steps give rows at equal distances, a quarter of the rows is close together. The globe adds both poles and both names of the date line.
    private static string Position(Random random, bool geographic, bool outside)
    {
        if (geographic)
        {
            return random.Next(12) switch
            {
                0 => $"{random.Next(-180, 181)} {(random.Next(2) == 0 ? 90 : -90)}",
                1 => $"{(random.Next(2) == 0 ? 180 : -180)} {random.Next(-9, 10) * 10}",
                < 4 => Text(10 + random.Next(0, 9) * 0.25) + " " + Text(50 + random.Next(0, 9) * 0.25),
                < 7 => $"{random.Next(-11, 12) * 15} {random.Next(-5, 6) * 15}",
                _ => Text(random.NextDouble() * 360 - 180) + " " + Text(Math.Asin(random.NextDouble() * 2 - 1) * 180 / Math.PI),
            };
        }
        return outside ? $"{random.Next(-100, 200)} {random.Next(101, 200)}"
            : random.Next(4) == 0 ? Text(40 + random.Next(0, 9) * 0.25) + " " + Text(60 + random.Next(0, 9) * 0.25)
            : random.Next(2) == 0 ? $"{random.Next(0, 21) * 5} {random.Next(0, 21) * 5}"
            : Text(random.NextDouble() * 100) + " " + Text(random.NextDouble() * 100);
    }

    private static string Box(Random random, bool geographic, bool outside)
    {
        double width = random.Next(1, geographic ? 60 : 70), height = random.Next(1, geographic ? 40 : 70);
        double x = geographic ? random.Next(-180, 121) : random.Next(outside ? -60 : 0, 100 - (int)width + (outside ? 60 : 1));
        double y = geographic ? random.Next(-85, 85 - (int)height) : random.Next(outside ? -60 : 0, 100 - (int)height + (outside ? 60 : 1));
        return $"POLYGON(({Text(x)} {Text(y)},{Text(x + width)} {Text(y)},{Text(x + width)} {Text(y + height)},{Text(x)} {Text(y + height)},{Text(x)} {Text(y)}))";
    }

    private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
