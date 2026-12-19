using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static partial class GraphExpressionEvaluator
{
    internal static DatabaseVector Vector(object?[] list, GraphEvaluationContext context)
    {
        if (list.Length is < 1 or > 16_000) { throw new GraphPlanningException("CG02013", ErrorMessages.VectorInvalid); }
        using var memory = context.Operation?.QueryBudget?.Memory.Reserve(96 + 8L * list.Length);
        var components = new float[list.Length];
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i] is not { } item || !IsNumber(item))
            { throw new GraphPlanningException("CG02013", ErrorMessages.VectorInvalid); }
            float value = Convert.ToSingle(item, CultureInfo.InvariantCulture);
            if (!float.IsFinite(value) || value == 0 && Convert.ToDouble(item, CultureInfo.InvariantCulture) != 0)
            { throw new GraphPlanningException("CG02013", ErrorMessages.VectorInvalid); }
            components[i] = value;
        }
        return DatabaseVector.Create(components);
    }

    private static GraphPoint? Point(IReadOnlyDictionary<string, object?> fields)
    {
        bool hasNull = false;
        foreach (var entry in fields)
        {
            if (entry.Key is not ("x" or "y" or "z" or "longitude" or "latitude" or "height" or "crs" or "srid"))
            { throw new GraphPlanningException("CG02013", ErrorMessages.PointInvalid); }
            hasNull |= entry.Value is null;
        }
        if (hasNull) { return null; }
        bool geographic = fields.ContainsKey("longitude") || fields.ContainsKey("latitude");
        bool height = fields.ContainsKey("height");
        bool z = fields.ContainsKey("z");
        if (geographic && (fields.ContainsKey("x") || fields.ContainsKey("y")) ||
            height && (!geographic || z) || fields.ContainsKey("crs") && fields.ContainsKey("srid"))
        { throw new GraphPlanningException("CG02013", ErrorMessages.PointInvalid); }

        double x = Coordinate(geographic ? "longitude" : "x");
        double y = Coordinate(geographic ? "latitude" : "y");
        double? third = height ? Coordinate("height") : z ? Coordinate("z") : null;
        int srid = geographic ? third.HasValue ? 4979 : 4326 : third.HasValue ? 9157 : 7203;
        if (fields.TryGetValue("crs", out var name))
        {
            srid = (name as string)?.ToLowerInvariant() switch
            {
                "cartesian" => 7203, "cartesian-3d" => 9157,
                "wgs-84" or "wgs-84-2d" => 4326, "wgs-84-3d" => 4979,
                "unspecified" => 0,
                _ => throw new GraphPlanningException("CG02013", ErrorMessages.PointInvalid),
            };
        }
        else if (fields.TryGetValue("srid", out var id))
        {
            if (GraphScalarFunctions.Kind(id) != GraphFunctionKind.Integral)
            { throw new GraphPlanningException("CG02013", ErrorMessages.PointInvalid); }
            srid = Convert.ToInt32(id, CultureInfo.InvariantCulture);
        }
        if (geographic && srid is not (4326 or 4979))
        { throw new GraphPlanningException("CG02013", ErrorMessages.PointInvalid); }
        return GraphPoint.Create(srid, x, y, third);

        double Coordinate(string key)
        {
            if (!fields.TryGetValue(key, out var item) || item is null || !IsNumber(item))
            { throw new GraphPlanningException("CG02013", ErrorMessages.PointInvalid); }
            return Convert.ToDouble(item, CultureInfo.InvariantCulture);
        }
    }

    private static object? PointMember(GraphPoint point, string key) => key switch
    {
        "x" => point.X, "y" => point.Y, "z" => point.Z,
        "longitude" when point.Srid is 4326 or 4979 => point.X,
        "latitude" when point.Srid is 4326 or 4979 => point.Y,
        "height" when point.Srid is 4326 or 4979 => point.Z,
        "crs" => point.Crs, "srid" => (long)point.Srid,
        _ => throw new GraphPlanningException("CG02013", ErrorMessages.PointInvalid),
    };
}
