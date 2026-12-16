using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types;

/// <summary>
/// An immutable planar geometry. Equality compares the SRID, kind, coordinate order and part structure.
/// </summary>
[DebuggerDisplay("{Kind} (SRID = {Srid}, Empty = {IsEmpty})")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class DatabaseGeometry : IEquatable<DatabaseGeometry>
{
    private readonly DatabaseCoordinate[] _coordinates;
    private readonly DatabaseGeometry[] _parts;
    private readonly int _pointCount;
    private readonly int _partCount;
    private readonly int _depth;
    private readonly bool _incomplete;

    internal DatabaseGeometry(DatabaseGeometryKind kind, DatabaseCoordinate[] coordinates, DatabaseGeometry[] parts, int srid)
    {
        if (srid < 0) { throw new DatabaseTypeException(ErrorMessages.SpatialReference); }
        if (kind is < DatabaseGeometryKind.Point or > DatabaseGeometryKind.GeometryCollection ||
            kind == DatabaseGeometryKind.Point && coordinates.Length > 1 ||
            (kind <= DatabaseGeometryKind.LineString ? parts.Length != 0 : coordinates.Length != 0))
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
        }

        Kind = kind;
        Srid = srid;
        _coordinates = coordinates;
        _parts = parts;
        _pointCount = coordinates.Length;
        _partCount = parts.Length;
        _depth = 1;
        _incomplete = kind == DatabaseGeometryKind.LineString && coordinates.Length == 1;
        foreach (var part in parts)
        {
            if (part is null || kind != DatabaseGeometryKind.GeometryCollection && part.Kind != ChildKind(kind))
            {
                throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
            }
            if (part.Srid != srid) { throw new DatabaseTypeException(ErrorMessages.SpatialReference); }
            _incomplete |= part._incomplete || kind == DatabaseGeometryKind.Polygon &&
                (part.Coordinates.IsEmpty || !SpatialBudget.IsComplete(part.Coordinates.Length, true,
                    part.Coordinates[0], part.Coordinates[^1]));
            _depth = Math.Max(_depth, 1 + part._depth);
            _pointCount += part._pointCount;
            _partCount += part._partCount;
            SpatialBudget.Check(_depth, _pointCount, _partCount);
        }
    }

    /// <summary>
    /// Gets the shape, including for an empty value.
    /// </summary>
    public DatabaseGeometryKind Kind { get; }

    /// <summary>
    /// Gets the spatial reference identifier shared by every part. Zero means unspecified.
    /// </summary>
    public int Srid { get; }

    /// <summary>
    /// Gets whether the entire geometry has no positions.
    /// </summary>
    public bool IsEmpty => _pointCount == 0;

    /// <summary>
    /// Gets the positions of a point or line string. Other kinds have parts instead.
    /// </summary>
    public ReadOnlySpan<DatabaseCoordinate> Coordinates => _coordinates;

    /// <summary>
    /// Gets collection members or polygon rings in order, with the exterior ring first.
    /// </summary>
    public ReadOnlySpan<DatabaseGeometry> Parts => _parts;

    /// <summary>
    /// Copies the supplied positions or parts. This also allows constructing unclosed or short
    /// rings and lines for validity diagnosis. Interchange formats require complete structures.
    /// </summary>
    /// <param name="kind">The shape to construct.</param>
    /// <param name="coordinates">Zero or one point position, or the positions of a line string.</param>
    /// <param name="parts">Line strings for polygon rings, or members of a collection.</param>
    /// <param name="srid">The reference identifier shared by all parts.</param>
    /// <returns>The new geometry. Omit both spans for an empty shape.</returns>
    /// <exception cref="DatabaseTypeException">Invalid shape, part kind, SRID or size.</exception>
    public static DatabaseGeometry Create(DatabaseGeometryKind kind, ReadOnlySpan<DatabaseCoordinate> coordinates = default,
        ReadOnlySpan<DatabaseGeometry> parts = default, int srid = 0)
    {
        SpatialBudget.Check(1, coordinates.Length, parts.Length);
        return new(kind, coordinates.ToArray(), parts.ToArray(), srid);
    }

    internal static DatabaseGeometryKind ChildKind(DatabaseGeometryKind kind) => kind switch
    {
        DatabaseGeometryKind.MultiPoint => DatabaseGeometryKind.Point,
        DatabaseGeometryKind.Polygon or DatabaseGeometryKind.MultiLineString => DatabaseGeometryKind.LineString,
        DatabaseGeometryKind.MultiPolygon => DatabaseGeometryKind.Polygon,
        _ => throw new DatabaseTypeException(ErrorMessages.SpatialInvalid),
    };

    /// <summary>
    /// Reads WKT or EWKT.
    /// </summary>
    /// <param name="text">A complete geometry.</param>
    /// <param name="srid">The reference identifier when omitted in the text.</param>
    /// <returns>The decoded geometry.</returns>
    /// <exception cref="DatabaseTypeException">Malformed, unsupported or oversized input.</exception>
    public static DatabaseGeometry Parse(ReadOnlySpan<char> text, int srid = 0) => GeometryText.Read(text, srid);

    /// <summary>
    /// Attempts to read WKT or EWKT.
    /// </summary>
    /// <param name="text">A complete geometry.</param>
    /// <param name="value">The geometry on success, otherwise null.</param>
    /// <returns>True for a well-formed geometry within the supported limits.</returns>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out DatabaseGeometry? value)
    {
        try { value = Parse(text); return true; }
        catch (DatabaseTypeException) { value = null; return false; }
    }

    /// <summary>
    /// Reads a complete WKB or EWKB geometry in either byte order.
    /// </summary>
    /// <param name="bytes">The geometry bytes.</param>
    /// <param name="srid">The reference identifier if absent from the bytes.</param>
    /// <returns>The decoded geometry.</returns>
    /// <exception cref="DatabaseTypeException">Malformed, unsupported or oversized input.</exception>
    public static DatabaseGeometry FromWkb(ReadOnlySpan<byte> bytes, int srid = 0) => GeometryBinary.Read(bytes, srid);

    /// <summary>
    /// Reads a UTF-8 GeoJSON geometry object.
    /// </summary>
    /// <param name="json">One geometry object.</param>
    /// <param name="srid">Reference metadata supplied out of band.</param>
    /// <returns>The decoded geometry.</returns>
    /// <exception cref="DatabaseTypeException">Malformed, unsupported or oversized input.</exception>
    public static DatabaseGeometry FromGeoJson(ReadOnlySpan<byte> json, int srid = 0) => GeometryJson.Read(json, srid);

    private void RequireComplete()
    {
        if (_incomplete) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
    }

    /// <summary>
    /// Formats this geometry as WKT or EWKT.
    /// </summary>
    /// <param name="includeSrid">Include the SRID prefix, even for zero.</param>
    /// <returns>Invariant text with round-trip ordinates.</returns>
    /// <exception cref="DatabaseTypeException">A line or ring is structurally incomplete.</exception>
    public string ToWkt(bool includeSrid = false)
    {
        RequireComplete();
        return GeometryText.Write(this, includeSrid);
    }

    /// <summary>
    /// Writes little-endian WKB or EWKB.
    /// </summary>
    /// <param name="includeSrid">Include the EWKB SRID flag and identifier at the root.</param>
    /// <returns>The encoded geometry.</returns>
    /// <exception cref="DatabaseTypeException">A line or ring is structurally incomplete.</exception>
    public byte[] ToWkb(bool includeSrid = false)
    {
        RequireComplete();
        return GeometryBinary.Write(this, includeSrid);
    }

    /// <summary>
    /// Writes a UTF-8 GeoJSON geometry object without CRS metadata.
    /// </summary>
    /// <returns>The encoded object.</returns>
    /// <exception cref="DatabaseTypeException">A line or ring is structurally incomplete.</exception>
    public byte[] ToGeoJson()
    {
        RequireComplete();
        return GeometryJson.Write(this);
    }

    /// <summary>
    /// Formats the value with its SRID when specified.
    /// </summary>
    /// <returns>EWKT or plain WKT for an unspecified reference.</returns>
    public override string ToString() => GeometryText.Write(this, Srid != 0);

    /// <inheritdoc />
    public bool Equals(DatabaseGeometry? other) => other is not null && Kind == other.Kind && Srid == other.Srid &&
        Coordinates.SequenceEqual(other.Coordinates) && Parts.SequenceEqual(other.Parts);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DatabaseGeometry other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Srid);
        foreach (var point in _coordinates) { hash.Add(point); }
        foreach (var part in _parts) { hash.Add(part); }
        return hash.ToHashCode();
    }

    private sealed class DebugView
    {
        private readonly DatabaseGeometry _value;

        public DebugView(DatabaseGeometry value) => _value = value;

        public DatabaseGeometryKind Kind => _value.Kind;
        public int Srid => _value.Srid;
        public bool IsEmpty => _value.IsEmpty;
    }
}
