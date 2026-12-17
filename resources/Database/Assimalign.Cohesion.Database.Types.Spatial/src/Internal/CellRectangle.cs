using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// An inclusive rectangle of leaf coordinates, represented by its endpoints only.
internal readonly record struct CellRectangle(int Face, int Left, int Bottom, int Right, int Top)
{
    internal static void AddGeography(List<CellRectangle> rectangles, ReadOnlySpan<DatabaseCoordinate> path,
        long padding, CancellationToken token)
    {
        const long scale = CubeVector.Scale;
        var min = new CubeVector(scale, scale, scale);
        var max = new CubeVector(-scale, -scale, -scale);
        foreach (var position in path)
        {
            token.ThrowIfCancellationRequested();
            var p = CubeVector.Project(Ray.From(position));
            min = CubeVector.Low(min, p);
            max = CubeVector.High(max, p);
        }

        // A minor arc or smaller polygon in an open coordinate hemisphere
        // lies in the cone of its vertices. Before radial projection, a convex
        // combination of cube points has infinity norm in [floor, scale].
        // Account for the one-unit uncertainty of every projected ordinate.
        long floor = Math.Max(Math.Max(min.X, -max.X),
            Math.Max(Math.Max(min.Y, -max.Y), Math.Max(min.Z, -max.Z))) - 1;
        var low = new CubeVector(-Upper(-min.X), -Upper(-min.Y), -Upper(-min.Z));
        var high = new CubeVector(Upper(max.X), Upper(max.Y), Upper(max.Z));
        for (int face = 0; face < 6; face++)
        {
            var a = low.Local(face);
            var b = high.Local(face);
            var end = CubeVector.High(a, b);
            if (end.Z < scale) { continue; }
            var start = CubeVector.Low(a, b);
            rectangles.Add(new(face, CubeVector.Leaf(start.X), CubeVector.Leaf(start.Y),
                CubeVector.Leaf(end.X), CubeVector.Leaf(end.Y)));
        }

        long Upper(long value)
        {
            if (floor <= 0) { return scale; }
            value++;
            if (value <= 0) { return value + padding; }
            if (value >= floor) { return scale; }
            return (long)(((Int128)value * scale + floor - 1) / floor) + padding;
        }
    }
}
