using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlCopyQueryCorpusTests
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY query decodes to the ordinary SELECT rows and projection names")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CopyToAsync_QueryCorpus_ShouldEqualSelect(bool csv, bool custom)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("copy-query-corpus", new());
        var database = await engine.CreateDatabaseAsync("app");
        await using var session = await database.CreateSessionAsync();
        await CreateTablesAsync(session);
        await CreateTypedRowsAsync(session);
        await session.ExecuteAsync("CREATE SEQUENCE cq_seq", cancellationToken: CancellationToken.None);
        string[] queries = File.ReadAllLines(Fixture("CopyQueries.sql"));
        queries.Distinct(StringComparer.Ordinal).Count().ShouldBe(224);
        string options = (csv, custom) switch
        {
            (true, true) => " WITH (FORMAT csv, DELIMITER '|', NULL 'nil', QUOTE '~', ESCAPE '!', HEADER, FORCE_QUOTE *, ENCODING 'UTF-8')",
            (true, false) => " (FORMAT csv)",
            (false, true) => " WITH (FORMAT text, DELIMITER '|', NULL '#NULL#', HEADER on, ENCODING 'UTF8')",
            _ => "",
        };

        foreach (string query in queries)
        {
            // Act
            var expected = new List<string?[]>();
            int width;
            await using (var result = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: CancellationToken.None))
            {
                width = result.Columns.Count;
                if (custom) { expected.Add(result.Columns.Select(column => column.Name).ToArray()); }
                await foreach (var record in result.GetRowsAsync(CancellationToken.None))
                {
                    expected.Add(result.Columns.Select(column => TextValue(record.GetValue(column.Ordinal), column.Type)).ToArray());
                }
            }

            using var output = new MemoryStream();
            long count = await session.CopyToAsync($"COPY ({query}) TO STDOUT{options}", output, CancellationToken.None);
            string bytes = Utf8.GetString(output.ToArray());
            var decoded = width == 0 ? DecodeZeroColumnRows(bytes) : csv
                ? DecodeCsv(bytes, custom ? '|' : ',', custom ? '~' : '"', custom ? '!' : '"', custom ? "nil" : "")
                : DecodeText(bytes, custom ? '|' : '\t', custom ? "#NULL#" : "\\N");

            // Assert
            count.ShouldBe(expected.Count - (custom ? 1 : 0), query);
            decoded.Count.ShouldBe(expected.Count, query);
            for (int row = 0; row < expected.Count; row++)
            {
                decoded[row].ShouldBe(expected[row], query + options + " row " + row);
            }
        }
    }

    // PostgreSQL 16.15 REL_16_15 (7d3e000c5961a544302072058a1184e9a588837b).
    // psql -X -qAt captured each COPY response in UTF-8. All setup tables/views were
    // temporary. The utility-after-rewrite case used an ON INSERT DO INSTEAD NOTIFY rule.
    [Fact(DisplayName = "Cohesion Test [Sql] - Query COPY matches PostgreSQL 16.15 text and CSV bytes and named refusals")]
    public async Task CopyToAsync_PostgreSqlCorpus_ShouldMatchCapturedBytes()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("copy-postgres-corpus", new());
        var database = await engine.CreateDatabaseAsync("app");
        await using var session = await database.CreateSessionAsync();
        await CreateTablesAsync(session);
        JsonElement[] cases = OracleRows().Where(item => item.TryGetProperty("copy", out _)).ToArray();
        cases.Length.ShouldBe(75);
        string utilityMessage = cases.Single(item => item.GetProperty("copy").GetString()!.Contains("cq_rule", StringComparison.Ordinal))
            .GetProperty("message").GetString()!;

        // Act / Assert
        foreach (var item in cases)
        {
            string sql = item.GetProperty("copy").GetString()!;
            using var output = new MemoryStream();
            if (item.TryGetProperty("refusal", out var refusal))
            {
                string code = refusal.GetString()!;
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.CopyToAsync(sql, output, CancellationToken.None), sql);
                var diagnostic = error.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
                diagnostic.Code.ShouldBe(code, sql);
                if (code == "CS01077") { diagnostic.Message.ShouldBe(item.GetProperty("message").GetString(), sql); }
                if (code == "CS01078") { diagnostic.Message.ShouldBe(utilityMessage, sql); }
                output.Length.ShouldBe(0, sql);
            }
            else
            {
                await session.CopyToAsync(sql, output, CancellationToken.None);
                output.ToArray().ShouldBe(Utf8.GetBytes(item.GetProperty("output").GetString()!), sql);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Query COPY reports the same missing parameter as the SELECT planner")]
    public async Task CopyToAsync_UnboundParameter_ShouldReportSelectDiagnostic()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("copy-query-parameter", new());
        var database = await engine.CreateDatabaseAsync("app");
        await using var session = await database.CreateSessionAsync();
        using var output = new MemoryStream();
        const string query = "SELECT @minimum AS cutoff";

        // Act
        var select = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));
        var copy = await Should.ThrowAsync<DatabaseException>(async () => await session.CopyToAsync($"COPY ({query}) TO STDOUT", output, CancellationToken.None));

        // Assert
        select.Diagnostics[0].Code.ShouldBe("CS01020");
        copy.Diagnostics[0].Code.ShouldBe(select.Diagnostics[0].Code);
        copy.Diagnostics[0].Message.ShouldBe(select.Diagnostics[0].Message);
        output.Length.ShouldBe(0);
    }

    private static string Fixture(string name, [CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", name);

    private static IEnumerable<JsonElement> OracleRows()
    {
        foreach (string line in File.ReadLines(Fixture("CopyPostgres16_15.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            yield return doc.RootElement.Clone();
        }
    }

    private static async Task CreateTablesAsync(SqlDatabaseSession session)
    {
        foreach (var item in OracleRows())
        {
            if (!item.TryGetProperty("setup", out var ddl)) { break; }
            await session.ExecuteAsync(ddl.GetString()!, cancellationToken: CancellationToken.None);
        }
    }

    private static async Task CreateTypedRowsAsync(SqlDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE TABLE cq_types(i TINYINT, s SMALLINT, n INT, b BIGINT, num NUMERIC(12,3), " +
            "r REAL, f DOUBLE PRECISION, ok BOOLEAN, txt TEXT, fixed CHAR(8), bytes BYTEA, d DATE, clock TIME, stamp TIMESTAMP, " +
            "instant TIMESTAMP WITH TIME ZONE, span INTERVAL, u UUID, j JSON, jb JSONB)", cancellationToken: CancellationToken.None);

        object?[] values = [(sbyte)-8, (short)16000, 20, 9999999999L, 17.300m, 1.25f, 2.500000000001,
            true, "é\t\n\r\f\v\b\\,\"|~!", "pad", new byte[] { 0, 254, 1 }, new DateOnly(2026, 4, 7),
            new TimeOnly(16, 5, 1).Add(TimeSpan.FromTicks(12345)), new DateTime(2025, 2, 1, 3, 4, 5).AddTicks(1234567),
            new DateTimeOffset(2000, 1, 1, 12, 13, 14, TimeSpan.FromHours(-5)), TimeSpan.FromDays(1) + TimeSpan.FromTicks(23),
            Guid.Parse("01020304-0506-0708-090a-0b0c0d0e0f10"), "{\"s\": \"a,b\"}", Utf8.GetBytes("{\"a\":1,\"b\":[null]}")];
        string[] names = Enumerable.Range(0, values.Length).Select(i => "p" + i).ToArray();
        string insert = "INSERT INTO cq_types VALUES(" + string.Join(',', names.Select(name => "@" + name)) + ")";
        await session.ExecuteAsync(insert, names.Zip(values).ToDictionary(pair => pair.First, pair => pair.Second), CancellationToken.None);
        await session.ExecuteAsync(insert, names.ToDictionary(name => name, _ => (object?)null), CancellationToken.None);
    }

    private static string? TextValue(object? value, DatabaseType type)
    {
        if (value is null) { return null; }
        return type switch
        {
            DatabaseType.JsonBinary => Utf8.GetString((byte[])value),
            DatabaseType.Character => ((string)value).TrimEnd(' '),
            _ => SqlCastText.Format(value),
        };
    }

    private static List<string?[]> DecodeZeroColumnRows(string text)
    {
        var rows = new List<string?[]>();
        foreach (char recordEnd in text)
        {
            recordEnd.ShouldBe('\n');
            rows.Add([]);
        }
        return rows;
    }

    private static List<string?[]> DecodeText(string text, char delimiter, string nullMarker)
    {
        var records = new List<string?[]>();
        var fields = new List<string?>();
        var decoded = new StringBuilder();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char current = text[i];
            if (current == delimiter || current == '\n')
            {
                fields.Add(text.AsSpan(start, i - start).SequenceEqual(nullMarker) ? null : decoded.ToString());
                decoded.Clear();
                start = i + 1;
                if (current == '\n') { records.Add(fields.ToArray()); fields.Clear(); }
            }
            else if (current == '\\')
            {
                decoded.Append(text[++i] switch
                {
                    'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', 'v' => '\v',
                    var literal => literal,
                });
            }
            else { decoded.Append(current); }
        }
        start.ShouldBe(text.Length, "COPY text record missing its final LF");
        return records;
    }

    private static List<string?[]> DecodeCsv(string text, char delimiter, char quote, char escape, string nullMarker)
    {
        var records = new List<string?[]>();
        var fields = new List<string?>();
        var field = new StringBuilder();
        bool quoted = false, wasQuoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char current = text[i];
            if (quoted)
            {
                if (current == escape && i + 1 < text.Length && (text[i + 1] == quote || text[i + 1] == escape))
                { field.Append(text[++i]); }
                else if (current == quote) { quoted = false; }
                else { field.Append(current); }
            }
            else if (current == quote) { quoted = wasQuoted = true; }
            else if (current == delimiter || current == '\n')
            {
                string value = field.ToString();
                fields.Add(!wasQuoted && value == nullMarker ? null : value);
                field.Clear();
                wasQuoted = false;
                if (current == '\n') { records.Add(fields.ToArray()); fields.Clear(); }
            }
            else { field.Append(current); }
        }
        quoted.ShouldBeFalse("Unclosed COPY CSV field");
        fields.ShouldBeEmpty();
        field.Length.ShouldBe(0);
        return records;
    }
}
