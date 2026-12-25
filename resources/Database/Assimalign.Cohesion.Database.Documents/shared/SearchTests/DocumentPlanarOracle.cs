using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Database.Documents.Tests;

// Independent integer corpus. No index, geometry, or engine evaluator code.
internal sealed class DocumentPlanarOracle
{
    private readonly Dictionary<string, (int X, int Y, int Bucket, bool Valid)> _rows = new(StringComparer.Ordinal);
    private static readonly (int X, int Y)[] _polygon = [(-24, -16), (24, -16), (24, 16), (0, 0), (-24, 16)];

    internal const string Create = "CREATE INDEX points ON items(p) USING PLANAR";
    internal const string Custom = Create + " WITH {\"min\":-128,\"max\":128,\"bits\":4}";
    internal const string Nearest = "SELECT META(d).id AS id, PLANAR_DISTANCE(d.p,@q) AS dist FROM items d";
    internal const string Order = " ORDER BY PLANAR_DISTANCE(d.p,@q)";
    internal const string Box = "PLANAR_WITHIN_BOX(d.p,[-16,-16],[16,16])";
    internal const string Circle = "PLANAR_WITHIN_CIRCLE(d.p,[0,0],20)";
    internal const string Polygon = "PLANAR_WITHIN_POLYGON(d.p,[[-24,-16],[24,-16],[24,16],[0,0],[-24,16]])";

    internal string Put(string id, int seed)
    {
        int bucket = seed % 19;
        int x = (seed % 5 - 2) * 16 + seed * 73 % 11 - 5;
        int y = (seed / 5 % 5 - 2) * 16 + seed * 29 % 13 - 6;
        (x, y) = (seed % 31) switch
        {
            0 => (0, 0),
            1 => (-16, 16),
            2 => (16, 0),
            3 => (12, 16),
            4 => (-24, -16),
            5 => (12, 8),
            _ => (x, y)
        };
        string location = (seed % 97) switch
        {
            0 => "",
            1 => ",\"p\":null",
            2 => ",\"p\":[1]",
            3 => ",\"p\":[1,\"2\"]",
            4 => ",\"p\":{\"x\":0,\"y\":0}",
            _ => FormattableString.Invariant($",\"p\":[{x},{y}]")
        };
        _rows[id] = (x, y, bucket, seed % 97 >= 5);
        return "{\"bucket\":" + bucket.ToString(CultureInfo.InvariantCulture) + location + "}";
    }

    internal void Delete(string id) => _rows.Remove(id);

    internal DocumentPlanarOracle Copy()
    {
        var copy = new DocumentPlanarOracle();
        foreach (var row in _rows) { copy._rows.Add(row.Key, row.Value); }
        return copy;
    }

    internal (string Id, decimal? Distance)[] Page(string? predicate = null, int buckets = 19,
        bool ordered = false, bool last = false, int offset = 0, int count = int.MaxValue)
    {
        var rows = new List<(string Id, decimal? Distance)>();
        foreach (var (id, (x, y, bucket, valid)) in _rows)
        {
            if (bucket >= buckets || !valid && predicate is not null) { continue; }
            bool include = predicate switch
            {
                Box => x >= -16 && x <= 16 && y >= -16 && y <= 16,
                Circle => x * x + y * y <= 400,
                Polygon => Inside(x, y),
                null => true,
                _ => throw new ArgumentOutOfRangeException(nameof(predicate))
            };
            if (include) { rows.Add((id, valid ? DocumentNumberOracle.Printed(Math.Sqrt(x * x + y * y)) : null)); }
        }
        // OQL's sort is stable over ordinal identity order, even in a NULL tie.
        var sorted = ordered
            ? rows.OrderBy(row => last && row.Distance is null).ThenBy(row => row.Distance).ThenBy(row => row.Id, StringComparer.Ordinal)
            : rows.OrderBy(row => row.Id, StringComparer.Ordinal);
        return sorted.Skip(offset).Take(count).ToArray();
    }

    private static bool Inside(int x, int y)
    {
        bool inside = false;
        var a = _polygon[^1];
        foreach (var b in _polygon)
        {
            int cross = (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);
            if (cross == 0 && x >= Math.Min(a.X, b.X) && x <= Math.Max(a.X, b.X) &&
                y >= Math.Min(a.Y, b.Y) && y <= Math.Max(a.Y, b.Y)) { return true; }
            if ((a.Y > y) != (b.Y > y) && (cross > 0) == (b.Y > a.Y)) { inside = !inside; }
            a = b;
        }
        return inside;
    }
}
