namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed record GraphPointExtent(double MinX, double MinY, double MaxX, double MaxY)
{
    internal static GraphPointExtent From((double X, double Y)? minimum, (double X, double Y)? maximum)
    {
        var (minX, minY) = minimum ?? (-1_000_000d, -1_000_000d);
        var (maxX, maxY) = maximum ?? (1_000_000d, 1_000_000d);
        return new(minX, minY, maxX, maxY);
    }

    internal bool Valid => double.IsFinite(MinX) && double.IsFinite(MinY) &&
        double.IsFinite(MaxX) && double.IsFinite(MaxY) && MinX < MaxX && MinY < MaxY;
}
