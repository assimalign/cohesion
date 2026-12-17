using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal readonly record struct DocumentPlanarOptions(double Min, double Max, int Bits)
{
    // All Hilbert keys are positive. Reserve zero for a disjoint NULL-distance
    // posting list in the same nonunique tree and the same undo/retirement unit.
    internal static readonly IndexKey NullKey = IndexKey.FromUInt64(0);

    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal bool IsValid => double.IsFinite(Min) && double.IsFinite(Max) && Min < Max &&
        Bits is >= 1 and <= 30;

    internal IndexKey Key(JsonElement value, string index, System.Func<DocumentPlanarOptions, DatabaseCoordinate, ulong> cellAt)
    {
        if (Point(value) is not { } point) { return NullKey; }
        if (point.X < Min || point.Y < Min || point.X >= Max || point.Y >= Max)
        {
            throw new DocumentCatalogException("CD02032",
                string.Format(CultureInfo.InvariantCulture, ErrorMessages.PlanarExtent, index, Min, Max));
        }
        return IndexKey.FromUInt64(cellAt(this, point));
    }

    internal static DatabaseCoordinate? Point(object? value)
    {
        if (value is not JsonElement { ValueKind: JsonValueKind.Array } pair || pair.GetArrayLength() != 2 ||
            pair[0].ValueKind != JsonValueKind.Number || pair[1].ValueKind != JsonValueKind.Number ||
            !pair[0].TryGetDouble(out double x) || !pair[1].TryGetDouble(out double y) ||
            !double.IsFinite(x) || !double.IsFinite(y)) { return null; }
        return new DatabaseCoordinate(x, y);
    }
}

// Keep the options with the single immutable path. Ordinary definitions
// retain their original struct size, including in arrays of plan candidates.
internal sealed class DocumentPlanarPaths : ReadOnlyCollection<string>
{
    internal DocumentPlanarPaths(string path, DocumentPlanarOptions options) : base(new[] { path })
    {
        Options = options;
    }

    internal DocumentPlanarOptions Options { get; }
}
