using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

// Deviates from the repo RootNamespace rule because both test assemblies compile
// this helper in the Documents test namespace. Each test owns its own data.
namespace Assimalign.Cohesion.Database.Documents.Tests;

// Brute force over the JSON sent by the test. No production vector, metric,
// scan, or expression evaluator participates in the expected answers.
internal sealed class DocumentVectorOracle
{
    private readonly Dictionary<string, (int Bucket, float[]? Coordinates)> _rows = new(StringComparer.Ordinal);

    internal void Put(string id, string? json)
    {
        if (json is null) { _rows.Remove(id); return; }
        using var input = JsonDocument.Parse(json);
        var row = input.RootElement;
        _rows[id] = (row.GetProperty("bucket").GetInt32(), row.TryGetProperty("v", out var v) ? Narrow(v) : null);
    }

    internal static string Array(decimal[] values) =>
        "[" + string.Join(',', values.Select(value => value.ToString(CultureInfo.InvariantCulture))) + "]";

    private static float[]? Narrow(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0) { return null; }
        var coordinates = new float[array.GetArrayLength()];
        int position = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDecimal(out decimal value)) { return null; }
            float result = decimal.ToSingle(value);
            if (!float.IsFinite(result)) { return null; }
            coordinates[position++] = result;
        }
        return coordinates;
    }

    internal List<(string Id, decimal? Distance)> Rank(JsonElement target, string metric, int selectivity)
    {
        float[]? query = Narrow(target);
        var ranked = new List<(string Id, decimal? Distance)>();
        foreach (var (id, (bucket, vector)) in _rows)
        {
            if (bucket >= selectivity) { continue; }
            ranked.Add((id, vector is null || query is null || vector.Length != query.Length
                ? null : Measure(vector, query, metric)));
        }
        return ranked.OrderBy(entry => entry.Distance).ThenBy(entry => entry.Id, StringComparer.Ordinal).ToList();
    }

    private static decimal? Measure(float[] a, float[] b, string metric)
    {
        // Reproduce the specified four-lane reduction in scalar code.
        Span<double> dots = stackalloc double[4], left = stackalloc double[4], right = stackalloc double[4];
        dots.Clear();
        left.Clear();
        right.Clear();
        for (int lane = 0; lane < 4; lane++)
        {
            for (int i = lane; i < a.Length; i += 4)
            {
                double x = a[i], y = b[i];
                dots[lane] += metric is "L2" or "L2_SQUARED" ? (x - y) * (x - y) : x * y;
                left[lane] += x * x;
                right[lane] += y * y;
            }
        }
        double value = Sum(dots);
        if (metric == "DOT") { return DocumentNumberOracle.Printed(-value); }
        if (metric == "COSINE")
        {
            double scale = Math.Sqrt(Sum(left) * Sum(right));
            return scale == 0 ? null : DocumentNumberOracle.Printed(1 - Math.Clamp(value / scale, -1, 1));
        }
        double l2 = Math.Sqrt(value);
        return DocumentNumberOracle.Printed(metric == "L2" ? l2 : l2 * l2);

        static double Sum(ReadOnlySpan<double> lanes) => lanes[0] + lanes[1] + lanes[2] + lanes[3];
    }
}
