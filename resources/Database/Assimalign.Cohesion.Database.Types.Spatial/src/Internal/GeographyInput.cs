using System;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class GeographyInput
{
    internal static void Position(DatabaseCoordinate p)
    {
        if (Math.Abs(p.X) > 180 || Math.Abs(p.Y) > 90)
        {
            throw new SpatialException(SpatialErrorCode.InvalidPosition, ErrorMessages.InvalidPosition);
        }
    }

    internal static void Radius(double radius)
    {
        if (!(radius > 0) || !double.IsFinite(radius))
        {
            throw new SpatialException(SpatialErrorCode.InvalidRadius, ErrorMessages.InvalidRadius);
        }
    }

    internal static void Threshold(double distance)
    {
        if (distance < 0 || !double.IsFinite(distance))
        {
            throw new SpatialException(SpatialErrorCode.InvalidDistance, ErrorMessages.InvalidDistance);
        }
    }

    internal static void Reference(DatabaseGeography geography, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(geography);
        token.ThrowIfCancellationRequested();
        if (geography.Srid is not (4326 or 0))
        {
            throw new SpatialException(SpatialErrorCode.UnsupportedSrid, ErrorMessages.UnsupportedSrid);
        }
    }

    internal static void Compare(DatabaseGeography a, DatabaseGeography b, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        token.ThrowIfCancellationRequested();
        if (a.Srid != b.Srid) { throw new SpatialException(SpatialErrorCode.MixedSrid, ErrorMessages.MixedSrid); }
        Reference(a, token);
    }
}
