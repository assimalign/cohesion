namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Holds the explicit closed bounding box in a planar index declaration.
/// </summary>
/// <param name="XMin">The minimum x ordinate.</param>
/// <param name="YMin">The minimum y ordinate.</param>
/// <param name="XMax">The maximum x ordinate.</param>
/// <param name="YMax">The maximum y ordinate.</param>
public readonly record struct SqlSpatialExtent(double XMin, double YMin, double XMax, double YMax);
