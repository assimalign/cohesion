using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Types.Spatial;
using Assimalign.Cohesion.Database.Types;

var region = DatabaseGeometry.Parse("SRID=4326;POLYGON((0 0,6 0,6 6,0 6,0 0),(1 1,1 3,3 3,3 1,1 1))");
var point = DatabaseGeometry.FromGeoJson("""{"type":"Point","coordinates":[2,2]}"""u8, 4326);
var line = DatabaseGeometry.Parse("SRID=4326;LINESTRING(0 0,3 4)");
var geography = DatabaseGeography.FromWkb(region.ToWkb(true));
var seam = DatabaseGeography.Parse("LINESTRING(179 0,-179 0)");
var antipode = DatabaseGeography.Parse("POINT(179.999999 0)");
var origin = DatabaseGeography.Parse("POINT(0 0)");
var clockwise = DatabaseGeometry.Parse("POLYGON((0 0,0 1,1 0,0 0))");
var shapes = DatabaseGeometry.Parse("GEOMETRYCOLLECTION(POINT EMPTY,MULTIPOINT(1 2,3 4),MULTILINESTRING EMPTY,MULTIPOLYGON EMPTY)");
var index = SpatialCellIndex.CreateGeography(radius: 1);
var keys = index.Cover(seam);
var query = DatabaseGeography.Parse("POINT(180 0)");
var nearest = await index.NearestAsync(query.Geometry.Coordinates[0], query.Srid, 1, 64,
    Scan, (_, token) => new(SphericalGeography.Distance(query, seam, 1, token)!.Value));
if (keys.Length == 0 || index.Ranges(keys).Length == 0 || keys[0].EncodeKey().Length != 8 ||
    nearest.LimitReached || nearest.Matches.Length != 1 || nearest.Matches[0] != new SpatialNearestMatch(7, 0.0) ||
    !SphericalGeography.IsValid(geography, out _) || !SphericalGeography.Within(DatabaseGeography.Parse("POINT(180 0)"), seam) ||
    Math.Abs(SphericalGeography.Length(seam, 1) - Math.PI / 90) > 1e-15 ||
    Math.Abs(Wgs84Geography.Distance(origin, antipode)!.Value - 20003931.458625354) > 1.5e-8 ||
    Wgs84Geography.Area(geography) <= 0 || !PlanarGeometry.IsValid(region, out _) || PlanarGeometry.Area(region) != 32 || PlanarGeometry.Length(line) != 5 ||
    PlanarGeometry.Distance(region, point) != 1 || !PlanarGeometry.Disjoint(region, point) ||
    !PlanarGeometry.WithinDistance(region, point, 1) || PlanarGeometry.Within(point, region) ||
    !PlanarGeometry.Contains(region, DatabaseGeometry.Parse("SRID=4326;POINT(5 5)")) ||
    PlanarGeometry.Intersects(line, point) || !PlanarGeometry.Intersects(line, region) ||
    PlanarGeometry.Envelope(region)?.Max != new DatabaseCoordinate(6, 6) ||
    !DatabaseGeometry.FromGeoJson(shapes.ToGeoJson()).Equals(shapes) ||
    !DatabaseGeometry.FromGeoJson(clockwise.ToGeoJson()).Equals(clockwise) ||
    !DatabaseGeography.FromGeoJson(geography.ToGeoJson()).Equals(geography) ||
    !DatabaseGeometry.FromWkb(region.ToWkb(true)).Equals(region) ||
    !geography.Equals(DatabaseValueCodec.DecodeComponent(DatabaseValueCodec.EncodeComponent(geography))) ||
    !DatabaseGeometry.Parse(region.ToString()).Equals(region))
{
    return 1;
}
try
{
    PlanarGeometry.Distance(shapes, region);
    return 1;
}
catch (SpatialException error) when (error.Code == SpatialErrorCode.MixedSrid)
{
    Console.WriteLine("Database.Types.Spatial NativeAOT: checks passed.");
    return 0;
}

async IAsyncEnumerable<ulong> Scan(SpatialKeyRange range, [EnumeratorCancellation] CancellationToken cancellationToken)
{
    await Task.CompletedTask;
    foreach (var key in keys)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (key.Id >= range.Start && key.Id <= range.End) { yield return 7; }
    }
}
