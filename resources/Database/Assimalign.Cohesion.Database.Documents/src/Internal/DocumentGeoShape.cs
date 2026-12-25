using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed class DocumentGeoShape
{
    internal static SpatialCellIndex Grid { get; } = SpatialCellIndex.CreateGeography(
        4326, SphericalGeography.MongoDbRadius, DocumentSpatialIndexOptions.GeoCoveringLimit);

    private DocumentGeoShape(DatabaseGeography geography, double metres, long workspace)
    {
        Geography = geography;
        Metres = metres;
        Workspace = workspace;
    }

    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal DatabaseGeography Geography { get; }

    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal double Metres { get; }

    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal long Workspace { get; }

    internal static bool IsPredicate(string name) => name is "GEO_WITHIN" or "GEO_INTERSECTS" or "GEO_WITHIN_DISTANCE";

    internal static bool IsFunction(string name) => name == "GEO_DISTANCE" || IsPredicate(name);

    internal static bool FixedArguments(OqlCallExpression call)
    {
        for (int i = 1; i < call.Arguments.Count; i++)
        {
            if (!Fixed(call.Arguments[i])) { return false; }
        }
        return true;

        static bool Fixed(OqlExpression expression)
        {
            switch (expression)
            {
                case OqlObjectExpression obj:
                    for (int i = 0; i < obj.Members.Count; i++) { if (!Fixed(obj.Members[i].Value)) { return false; } }
                    return true;
                case OqlArrayExpression array:
                    for (int i = 0; i < array.Elements.Count; i++) { if (!Fixed(array.Elements[i])) { return false; } }
                    return true;
                default:
                    return expression is OqlLiteralExpression or OqlParameterExpression or OqlMissingExpression or
                        OqlUnaryExpression { Operator: "-" or "+", Operand: OqlLiteralExpression or OqlParameterExpression };
            }
        }
    }

    internal static DocumentPlanningException Invalid() => new("CD02034", ErrorMessages.GeoQueryInvalid);

    // Borrow the original UTF-8, preserving member names, duplicates and numeric
    // precision. Admit the parsed tree and temporary topology buffers before
    // entering Types. Even a compact [0,0] position occupies five input bytes.
    internal static DatabaseGeography? Read(object? value, Action<long>? reserve, CancellationToken token)
    {
        if (value is not JsonElement { ValueKind: JsonValueKind.Object } json) { return null; }
        return Parse(JsonMarshal.GetRawUtf8Value(json), reserve, token);
    }

    private static DatabaseGeography? Parse(ReadOnlySpan<byte> bytes, Action<long>? reserve, CancellationToken token)
    {
        reserve?.Invoke(16_384L + 128L * bytes.Length);
        token.ThrowIfCancellationRequested();
        try
        {
            var geography = DatabaseGeography.FromGeoJson(bytes);
            return SphericalGeography.IsValid(geography, out _, token) ? geography : null;
        }
        catch (DatabaseTypeException) { return null; }
    }

    internal static HashSet<IndexKey> Keys(JsonElement value, Action<long> reserve, CancellationToken token)
    {
        reserve(8192L + 256L * DocumentSpatialIndexOptions.GeoCoveringLimit);
        var keys = new HashSet<IndexKey>();
        if (Read(value, reserve, token) is { Geometry.IsEmpty: false } shape)
        {
            foreach (var cell in Grid.Cover(shape, cancellationToken: token))
            {
                keys.Add(IndexKey.FromUInt64(cell.Id));
            }
        }
        return keys;
    }

    internal static DocumentGeoShape Create(string name, object? value, object? threshold, CancellationToken token,
        Action<long>? reserve = null, Action<long>? retain = null)
    {
        if (value is not JsonElement { ValueKind: JsonValueKind.Object } json) { throw Invalid(); }
        return FromJson(name, JsonMarshal.GetRawUtf8Value(json), threshold, token, reserve, retain);
    }

    internal static DocumentGeoShape FromJson(string name, ReadOnlySpan<byte> bytes, object? threshold,
        CancellationToken token, Action<long>? reserve, Action<long>? retain)
    {
        double metres = name == "GEO_WITHIN_DISTANCE" ? Number(threshold) : 0;
        if (!double.IsFinite(metres) || metres < 0) { throw Invalid(); }
        retain?.Invoke(1024L + 32L * bytes.Length);
        var shape = Parse(bytes, reserve, token) ?? throw Invalid();
        return new DocumentGeoShape(shape, metres, 128L * bytes.Length);
    }

    internal static double Number(object? value) => value switch
    {
        decimal number => (double)number,
        long number => number,
        double number => number,
        float number => number,
        JsonElement { ValueKind: JsonValueKind.Number } number => number.GetDouble(),
        _ => throw Invalid()
    };

    internal double? Measure(DatabaseGeography stored, CancellationToken token) =>
        SphericalGeography.Distance(stored, Geography, SphericalGeography.MongoDbRadius, token);

    internal object? Evaluate(string name, object? value, CancellationToken token, DocumentAggregateMemory? memory = null)
    {
        using var scratch = memory?.Reserve();
        scratch?.Charge(Workspace);
        var stored = Read(value, scratch is null ? null : scratch.Charge, token);
        if (stored is null) { return null; }
        return name switch
        {
            "GEO_DISTANCE" => Measure(stored, token) is { } metres ? ApproximateNumber.ToDecimal(metres) : null,
            "GEO_WITHIN" => SphericalGeography.Covers(Geography, stored, token),
            "GEO_INTERSECTS" => SphericalGeography.Intersects(stored, Geography, token),
            "GEO_WITHIN_DISTANCE" => SphericalGeography.WithinDistance(stored, Geography, Metres, SphericalGeography.MongoDbRadius, token),
            _ => throw Invalid()
        };
    }
}
