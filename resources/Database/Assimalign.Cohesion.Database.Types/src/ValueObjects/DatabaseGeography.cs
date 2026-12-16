using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Assimalign.Cohesion.Database.Types;

/// <summary>
/// An immutable WGS84 shape with longitude and latitude in degrees.
/// </summary>
[DebuggerDisplay("{Geometry.Kind} (SRID = {Srid})")]
public sealed class DatabaseGeography : IEquatable<DatabaseGeography>
{
    private DatabaseGeography(DatabaseGeometry geometry) => Geometry = geometry;

    /// <summary>
    /// Gets the validated shape, including the positions and parts.
    /// </summary>
    public DatabaseGeometry Geometry { get; }

    /// <summary>
    /// Gets the spatial reference identifier.
    /// </summary>
    public int Srid => Geometry.Srid;

    /// <summary>
    /// Interprets an existing geometry as longitude and latitude without changing its SRID.
    /// </summary>
    /// <param name="geometry">A geometry with SRID 4326 or unspecified SRID 0.</param>
    /// <returns>The validated geography.</returns>
    /// <exception cref="ArgumentNullException">The geometry is null.</exception>
    /// <exception cref="DatabaseTypeException">The reference or an ordinate is outside the geographic domain.</exception>
    public static DatabaseGeography Create(DatabaseGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        Validate(geometry);
        return new(geometry);
    }

    private static void Validate(DatabaseGeometry geometry)
    {
        if (geometry.Srid is not (4326 or 0)) { throw new DatabaseTypeException(ErrorMessages.GeographyRange); }
        foreach (var point in geometry.Coordinates) { ValidateCoordinate(point); }
        foreach (var part in geometry.Parts) { Validate(part); }
    }

    internal static void ValidateCoordinate(DatabaseCoordinate point)
    {
        if (point.X is < -180 or > 180 || point.Y is < -90 or > 90)
        {
            throw new DatabaseTypeException(ErrorMessages.GeographyRange);
        }
    }

    /// <summary>
    /// Reads WKT or EWKT, defaulting to SRID 4326.
    /// </summary>
    /// <param name="text">The complete text.</param>
    /// <returns>The validated geography.</returns>
    /// <exception cref="DatabaseTypeException">Invalid, unsupported or oversized geography.</exception>
    public static DatabaseGeography Parse(ReadOnlySpan<char> text) => Create(DatabaseGeometry.Parse(text, 4326));

    /// <summary>
    /// Attempts to read WKT or EWKT as geography.
    /// </summary>
    /// <param name="text">The complete text.</param>
    /// <param name="value">The decoded value or null on failure.</param>
    /// <returns>True when the input is a supported geography.</returns>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out DatabaseGeography? value)
    {
        try { value = Parse(text); return true; }
        catch (DatabaseTypeException) { value = null; return false; }
    }

    /// <summary>
    /// Reads WKB or EWKB, defaulting to SRID 4326.
    /// </summary>
    /// <param name="bytes">The complete geometry bytes.</param>
    /// <returns>The validated geography.</returns>
    /// <exception cref="DatabaseTypeException">Invalid, unsupported or oversized geography.</exception>
    public static DatabaseGeography FromWkb(ReadOnlySpan<byte> bytes) => Create(DatabaseGeometry.FromWkb(bytes, 4326));

    /// <summary>
    /// Reads a UTF-8 GeoJSON geometry with SRID 4326.
    /// </summary>
    /// <param name="json">The complete object.</param>
    /// <returns>The validated geography.</returns>
    /// <exception cref="DatabaseTypeException">Invalid, unsupported or oversized geography.</exception>
    public static DatabaseGeography FromGeoJson(ReadOnlySpan<byte> json) => Create(DatabaseGeometry.FromGeoJson(json, 4326));

    /// <summary>
    /// Formats WKT or EWKT.
    /// </summary>
    /// <param name="includeSrid">Include the reference identifier.</param>
    /// <returns>Invariant text.</returns>
    /// <exception cref="DatabaseTypeException">A line or ring is structurally incomplete.</exception>
    public string ToWkt(bool includeSrid = false) => Geometry.ToWkt(includeSrid);

    /// <summary>
    /// Writes little-endian WKB or EWKB.
    /// </summary>
    /// <param name="includeSrid">Include the reference identifier.</param>
    /// <returns>The encoded geometry.</returns>
    /// <exception cref="DatabaseTypeException">A line or ring is structurally incomplete.</exception>
    public byte[] ToWkb(bool includeSrid = false) => Geometry.ToWkb(includeSrid);

    /// <summary>
    /// Writes a UTF-8 GeoJSON geometry object.
    /// </summary>
    /// <returns>The encoded geometry.</returns>
    /// <exception cref="DatabaseTypeException">A line or ring is structurally incomplete.</exception>
    public byte[] ToGeoJson() => Geometry.ToGeoJson();

    /// <inheritdoc />
    public override string ToString() => Internal.GeometryText.Write(Geometry, true);

    /// <inheritdoc />
    public bool Equals(DatabaseGeography? other) => other is not null && Geometry.Equals(other.Geometry);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DatabaseGeography other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Geometry.GetHashCode();
}
