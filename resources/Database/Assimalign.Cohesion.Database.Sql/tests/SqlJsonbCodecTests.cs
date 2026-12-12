using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>Recorded PostgreSQL JSONB output, structural order, and bounded admission.</summary>
public sealed class SqlJsonbCodecTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB canonical text replays PostgreSQL numeric, string and container output")]
    public void Normalize_PostgresDocuments_ShouldMatchOutputAndBeIdempotent()
    {
        int count = 0;
        foreach (var row in Corpus("JsonbCanonicalPostgres16.txt"))
        {
            string raw = row[0].GetString()!;
            string expected = row[1].GetString()!;
            var cell = SqlJsonbValue.Normalize(raw);
            Encoding.UTF8.GetString(cell.Text).ShouldBe(expected, raw);
            SqlJsonbValue.Normalize(cell.Text).Text.ShouldBe(cell.Text);
            count++;
        }
        count.ShouldBe(688);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB order replays the PostgreSQL B-tree comparator")]
    public void Compare_PostgresPairs_ShouldMatchOracle()
    {
        int count = 0;
        foreach (var row in Corpus("JsonbOrderPostgres16.txt"))
        {
            var left = SqlJsonbValue.Normalize(row[0].GetString()!);
            var right = SqlJsonbValue.Normalize(row[1].GetString()!);
            Math.Sign(SqlValueComparer.Compare(left, right)).ShouldBe(row[2].GetInt32(), row.GetRawText());
            if (row[2].GetInt32() == 0)
            {
                SqlValueComparer.GetHashCode(left, Collation.Binary).ShouldBe(SqlValueComparer.GetHashCode(right, Collation.Binary), row.GetRawText());
            }
            count++;
        }
        count.ShouldBe(760);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB comparison, hashing, spill sort keys and index bytes agree on random triples")]
    public void Compare_RandomTriples_ShouldAgreeAcrossKeyConsumers()
    {
        // Include distinct source spellings of equal nested numbers as well as the generated corpus.
        var documents = Corpus("JsonbCanonicalPostgres16.txt").Select(row => row[0].GetString()!)
            .Concat(["{\"a\":[1.0,-0e9]}", "{\"a\": [1.00, 0.00]}", "[[]]", "[null]"]);
        var values = documents.Select(input =>
        {
            var cell = SqlJsonbValue.Normalize(input);
            var writer = new DatabaseKeyWriter();
            SqlRowCodec.AppendKeyValue(writer, DatabaseType.JsonBinary, cell, Collation.Binary);
            SqlTempSortKeyCodec.TryEncode([cell], [new(false, true, Collation.Binary)], new byte[1], out var sort).ShouldBeTrue();
            return (Cell: cell, Index: writer.ToArray(), Sort: sort);
        }).ToArray();
        var random = new Random(1798);
        for (int index = 0; index < 5000; index++)
        {
            int a = random.Next(values.Length), b = random.Next(values.Length), c = random.Next(values.Length);
            int ab = Compare(a, b), bc = Compare(b, c);
            if (ab <= 0 && bc <= 0) { Compare(a, c).ShouldBeLessThanOrEqualTo(0); }
        }
        Compare(values.Length - 4, values.Length - 3).ShouldBe(0);

        int Compare(int a, int b)
        {
            var left = values[a];
            var right = values[b];
            int order = Math.Sign(SqlValueComparer.Compare(left.Cell, right.Cell));
            order.ShouldBe(-Math.Sign(SqlValueComparer.Compare(right.Cell, left.Cell)));
            order.ShouldBe(Math.Sign(left.Sort.AsSpan().SequenceCompareTo(right.Sort)));
            order.ShouldBe(Math.Sign(left.Index.AsSpan().SequenceCompareTo(right.Index)));
            if (order == 0)
            {
                SqlValueComparer.GetHashCode(left.Cell, Collation.Binary).ShouldBe(SqlValueComparer.GetHashCode(right.Cell, Collation.Binary));
            }
            return order;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSONB checks dropped duplicates, Unicode and numeric admission bounds")]
    [InlineData("{\"x\":1e131072,\"x\":0}", "CS02084")]
    [InlineData("1e-16384", "CS02084")]
    [InlineData("0e1073741824", "CS02084")]
    [InlineData("{\"x\":\"\\u0000\",\"x\":0}", "CS02078")]
    [InlineData("{\"\\u0000\":0}", "CS02078")]
    [InlineData("\"\\ud800\"", "CS02078")]
    [InlineData("\"\\udc00\"", "CS02078")]
    public void Normalize_InvalidValue_ShouldRejectBeforeStorage(string raw, string code)
    {
        var failure = Should.Throw<SqlExecutionException>(() => SqlJsonbValue.Normalize(raw));
        failure.Diagnostics[0].Code.ShouldBe(code);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB depth, allocation and reusable order-key bounds")]
    public void Normalize_DepthAndAllocation_ShouldStayBounded()
    {
        string nested = new string('[', 128) + "1" + new string(']', 128);
        var valid = SqlJsonbValue.Normalize(nested);
        valid.Key.Length.ShouldBe(128 * 5 + 8);
        Should.Throw<SqlExecutionException>(() => SqlJsonbValue.Normalize("[" + nested + "]")).Diagnostics[0].Code.ShouldBe("CS02078");
        string oversized = new string(' ', 1_048_576) + "0";
        Should.Throw<SqlExecutionException>(() => SqlJsonbValue.Normalize(oversized)).Diagnostics[0].Code.ShouldBe("CS05094");

        string expanded = "[" + string.Join(',', Enumerable.Repeat("1e131071", 9)) + "]";
        Should.Throw<SqlExecutionException>(() => SqlJsonbValue.Normalize(expanded)).Diagnostics[0].Code.ShouldBe("CS05094");

        const string small = "{\"aa\":[1e2,\"\\u0041\"],\"x\":1.00,\"x\":-0.0}";
        _ = SqlJsonbValue.Normalize(small).Key;
        long before = GC.GetAllocatedBytesForCurrentThread();
        var value = SqlJsonbValue.Normalize(small);
        _ = value.Key;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.ShouldBeLessThan(4096L);

        var equivalent = SqlJsonbValue.Normalize(value.Text);
        SqlValueComparer.Compare(value, equivalent).ShouldBe(0);
        before = GC.GetAllocatedBytesForCurrentThread();
        int order = 0;
        for (int i = 0; i < 10_000; i++) { order |= SqlValueComparer.Compare(value, equivalent); }
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.ShouldBe(0);
        order.ShouldBe(0);
    }

    private static IEnumerable<JsonElement> Corpus(string name, [CallerFilePath] string source = "")
    {
        foreach (string line in File.ReadLines(Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", name)))
        {
            if (line.StartsWith('#')) { continue; }
            using var row = JsonDocument.Parse(line);
            yield return row.RootElement;
        }
    }
}
