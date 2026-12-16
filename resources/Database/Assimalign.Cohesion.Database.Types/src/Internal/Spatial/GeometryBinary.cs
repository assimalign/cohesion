using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Assimalign.Cohesion.Database.Types.Internal;

internal static class GeometryBinary
{
    private const uint sridFlag = 0x20000000;
    private const uint dimensionFlags = 0xc0000000;

    internal static DatabaseGeometry Read(ReadOnlySpan<byte> bytes, int srid)
    {
        var budget = new SpatialBudget();
        var result = ReadShape(ref bytes, ref budget, 1, srid, null, true, false)!;
        if (!bytes.IsEmpty) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
        return result;
    }

    // A component is self-delimiting EWKB. Skipping uses the same checks without building the tree.
    internal static DatabaseGeometry? Component(ReadOnlySpan<byte> source, ref int position, bool materialize, bool geography)
    {
        var bytes = source[position..];
        var budget = new SpatialBudget();
        var result = ReadShape(ref bytes, ref budget, 1, 0, null, materialize, geography);
        position = source.Length - bytes.Length;
        return result;
    }

    private static DatabaseGeometry? ReadShape(ref ReadOnlySpan<byte> bytes, ref SpatialBudget budget,
        int depth, int srid, DatabaseGeometryKind? parent, bool materialize, bool geography, bool little = true)
    {
        budget.Enter(depth);
        bool ring = parent == DatabaseGeometryKind.Polygon;
        var kind = DatabaseGeometryKind.LineString;
        if (!ring)
        {
            if (bytes.Length < 5 || bytes[0] > 1) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
            little = bytes[0] == 1;
            bytes = bytes[1..];
            uint code = Word(ref bytes, little);
            uint type = code & ~sridFlag;
            if ((code & dimensionFlags) != 0 || type is >= 1000 and < 4000)
            {
                throw new DatabaseTypeException(ErrorMessages.SpatialDimension);
            }
            if (type is < 1 or > 7) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
            kind = (DatabaseGeometryKind)type;
            if (parent.HasValue && parent != DatabaseGeometryKind.GeometryCollection && DatabaseGeometry.ChildKind(parent.Value) != kind)
            {
                throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
            }
            if ((code & sridFlag) != 0)
            {
                uint local = Word(ref bytes, little);
                if (local > int.MaxValue || depth > 1 && local != srid)
                {
                    throw new DatabaseTypeException(ErrorMessages.SpatialReference);
                }
                srid = (int)local;
            }
            if (geography && srid is not (0 or 4326)) { throw new DatabaseTypeException(ErrorMessages.GeographyRange); }
        }

        uint count = kind == DatabaseGeometryKind.Point ? 1 : Word(ref bytes, little);
        if (kind <= DatabaseGeometryKind.LineString)
        {
            if (count > SpatialBudget.MaxPoints) { throw new DatabaseTypeException(ErrorMessages.SpatialLimit); }
            if (count > bytes.Length / 16) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
            if (kind == DatabaseGeometryKind.Point && double.IsNaN(Ordinate(bytes, little)) &&
                double.IsNaN(Ordinate(bytes[8..], little)))
            {
                bytes = bytes[16..];
                count = 0;
            }

            budget.AddPoints((int)count);
            DatabaseCoordinate[] points = materialize ? new DatabaseCoordinate[count] : [];
            DatabaseCoordinate first = default, last = default;
            for (int i = 0; i < count; i++)
            {
                last = new(Ordinate(bytes, little), Ordinate(bytes[8..], little));
                if (geography) { DatabaseGeography.ValidateCoordinate(last); }
                if (i == 0) { first = last; }
                if (materialize) { points[i] = last; }
                bytes = bytes[16..];
            }
            if (kind == DatabaseGeometryKind.LineString) { SpatialBudget.ValidatePath((int)count, ring, first, last); }
            return materialize ? new DatabaseGeometry(kind, points, [], srid) : null;
        }

        if (count > SpatialBudget.MaxParts) { throw new DatabaseTypeException(ErrorMessages.SpatialLimit); }
        // Child payloads vary in size. Grow only as complete children arrive.
        List<DatabaseGeometry>? parts = materialize ? [] : null;
        for (int i = 0; i < count; i++)
        {
            var part = ReadShape(ref bytes, ref budget, depth + 1, srid, kind, materialize, geography, little);
            parts?.Add(part!);
        }
        return materialize ? new DatabaseGeometry(kind, [], parts!.ToArray(), srid) : null;
    }

    private static uint Word(ref ReadOnlySpan<byte> bytes, bool little)
    {
        if (bytes.Length < 4) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
        uint word = little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
        bytes = bytes[4..];
        return word;
    }

    private static double Ordinate(ReadOnlySpan<byte> bytes, bool little) =>
        little ? BinaryPrimitives.ReadDoubleLittleEndian(bytes) : BinaryPrimitives.ReadDoubleBigEndian(bytes);

    internal static byte[] Write(DatabaseGeometry geometry, bool includeSrid)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteShape(writer, geometry, includeSrid, false);
        return stream.ToArray();
    }

    private static void WriteShape(BinaryWriter writer, DatabaseGeometry geometry, bool includeSrid, bool ring)
    {
        if (!ring)
        {
            writer.Write((byte)1);
            writer.Write((uint)geometry.Kind | (includeSrid ? sridFlag : 0));
            if (includeSrid) { writer.Write(geometry.Srid); }
        }

        if (geometry.Kind == DatabaseGeometryKind.Point)
        {
            if (geometry.IsEmpty)
            {
                // WKB empty point uses two positive quiet NaNs.
                writer.Write(0x7ff8000000000000UL);
                writer.Write(0x7ff8000000000000UL);
                return;
            }
        }
        else
        {
            writer.Write(geometry.Kind == DatabaseGeometryKind.LineString ? geometry.Coordinates.Length : geometry.Parts.Length);
        }
        foreach (var p in geometry.Coordinates)
        {
            writer.Write(p.X);
            writer.Write(p.Y);
        }
        foreach (var part in geometry.Parts)
        {
            WriteShape(writer, part, false, geometry.Kind == DatabaseGeometryKind.Polygon);
        }
    }
}
