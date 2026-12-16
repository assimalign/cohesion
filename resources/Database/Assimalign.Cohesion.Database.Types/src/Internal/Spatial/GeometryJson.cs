using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Unicode;

namespace Assimalign.Cohesion.Database.Types.Internal;

internal static class GeometryJson
{
    internal static DatabaseGeometry Read(ReadOnlySpan<byte> json, int srid)
    {
        try
        {
            if (!Utf8.IsValid(json)) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = SpatialBudget.MaxDepth * 2 + 4 });
            var budget = new SpatialBudget();
            Next(ref reader);
            var value = ReadObject(ref reader, ref budget, 1, srid);
            if (reader.Read()) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
            return value;
        }
        catch (JsonException ex) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid, ex); }
        catch (InvalidOperationException ex) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid, ex); }
    }

    private static DatabaseGeometry ReadObject(ref Utf8JsonReader reader, ref SpatialBudget budget, int depth, int srid)
    {
        Require(reader, JsonTokenType.StartObject);
        SpatialBudget.Check(depth, 0, 0);
        DatabaseGeometryKind kind = default;
        bool collection = false;
        bool hasBounds = false;
        List<int>? reversals = null;
        // Retain the reader at the payload. JSON members can precede the type discriminator.
        Utf8JsonReader payload = default;
        while (Next(ref reader) != JsonTokenType.EndObject)
        {
            Require(reader, JsonTokenType.PropertyName);
            bool type = reader.ValueTextEquals("type"u8);
            bool bounds = reader.ValueTextEquals("bbox"u8);
            bool coordinates = reader.ValueTextEquals("coordinates"u8);
            bool geometries = reader.ValueTextEquals("geometries"u8);
            bool reversed = reader.ValueTextEquals("cohesion:reversedRings"u8);
            if (reader.ValueTextEquals("features"u8) || reader.ValueTextEquals("geometry"u8) ||
                reader.ValueTextEquals("properties"u8) || reader.ValueTextEquals("crs"u8))
            {
                throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
            }
            Next(ref reader);
            if (type)
            {
                if (kind != default) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
                Require(reader, JsonTokenType.String);
                for (var candidate = DatabaseGeometryKind.Point; candidate <= DatabaseGeometryKind.GeometryCollection; candidate++)
                {
                    if (reader.ValueTextEquals(GeometryText.Name(candidate))) { kind = candidate; break; }
                }
                if (kind == default) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
            }
            else if (bounds)
            {
                if (hasBounds) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
                hasBounds = true;
                Require(reader, JsonTokenType.StartArray);
                int count = 0;
                while (Next(ref reader) != JsonTokenType.EndArray)
                {
                    Require(reader, JsonTokenType.Number);
                    if (!double.IsFinite(reader.GetDouble())) { throw new DatabaseTypeException(ErrorMessages.SpatialCoordinate); }
                    if (++count > 4) { throw new DatabaseTypeException(ErrorMessages.SpatialDimension); }
                }
                if (count != 4) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
            }
            else if (reversed)
            {
                if (reversals is not null) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
                Require(reader, JsonTokenType.StartArray);
                reversals = [];
                while (Next(ref reader) != JsonTokenType.EndArray)
                {
                    Require(reader, JsonTokenType.Number);
                    if (reversals.Count >= SpatialBudget.MaxParts) { throw new DatabaseTypeException(ErrorMessages.SpatialLimit); }
                    if (!reader.TryGetInt32(out int index) || index < 0 || reversals.Count > 0 && index <= reversals[^1])
                    {
                        throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
                    }
                    reversals.Add(index);
                }
            }
            else if (coordinates || geometries)
            {
                if (payload.TokenType != JsonTokenType.None) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
                Require(reader, JsonTokenType.StartArray);
                collection = geometries;
                payload = reader;
            }
            reader.Skip();
        }
        if (kind == default || collection != (kind == DatabaseGeometryKind.GeometryCollection))
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
        }
        var shape = ReadArray(ref payload, ref budget, depth, srid, kind, false);
        if (reversals is null) { return shape; }
        if (kind is not (DatabaseGeometryKind.Polygon or DatabaseGeometryKind.MultiPolygon))
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
        }
        return GeoJsonRings.Orient(shape, reversals, restore: true);
    }

    private static DatabaseGeometry ReadArray(ref Utf8JsonReader reader, ref SpatialBudget budget, int depth,
        int srid, DatabaseGeometryKind kind, bool ring)
    {
        budget.Enter(depth);
        Require(reader, JsonTokenType.StartArray);
        Next(ref reader);
        if (!ring && reader.TokenType == JsonTokenType.EndArray) { return new(kind, [], [], srid); }
        if (kind == DatabaseGeometryKind.Point)
        {
            budget.AddPoints(1);
            return new(kind, [Position(ref reader)], [], srid);
        }
        if (kind == DatabaseGeometryKind.LineString)
        {
            var points = new List<DatabaseCoordinate>();
            while (reader.TokenType != JsonTokenType.EndArray)
            {
                Require(reader, JsonTokenType.StartArray);
                Next(ref reader);
                budget.AddPoints(1);
                points.Add(Position(ref reader));
                Next(ref reader);
            }
            if (points.Count == 0) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
            SpatialBudget.ValidatePath(points.Count, ring, points[0], points[^1]);
            return new(kind, points.ToArray(), [], srid);
        }

        var parts = new List<DatabaseGeometry>();
        while (reader.TokenType != JsonTokenType.EndArray)
        {
            parts.Add(kind == DatabaseGeometryKind.GeometryCollection
                ? ReadObject(ref reader, ref budget, depth + 1, srid)
                : ReadArray(ref reader, ref budget, depth + 1, srid, DatabaseGeometry.ChildKind(kind), kind == DatabaseGeometryKind.Polygon));
            Next(ref reader);
        }
        return new(kind, [], parts.ToArray(), srid);
    }

    private static DatabaseCoordinate Position(ref Utf8JsonReader reader)
    {
        Require(reader, JsonTokenType.Number);
        double x = reader.GetDouble();
        Next(ref reader);
        Require(reader, JsonTokenType.Number);
        double y = reader.GetDouble();
        if (Next(ref reader) == JsonTokenType.Number) { throw new DatabaseTypeException(ErrorMessages.SpatialDimension); }
        Require(reader, JsonTokenType.EndArray);
        return new(x, y);
    }

    private static JsonTokenType Next(ref Utf8JsonReader reader)
    {
        if (!reader.Read()) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
        return reader.TokenType;
    }

    private static void Require(in Utf8JsonReader reader, JsonTokenType token)
    {
        if (reader.TokenType != token) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
    }

    internal static byte[] Write(DatabaseGeometry geometry)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        WriteShape(writer, geometry, true);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteShape(Utf8JsonWriter writer, DatabaseGeometry geometry, bool named)
    {
        bool collection = geometry.Kind == DatabaseGeometryKind.GeometryCollection;
        List<int>? reversals = null;
        if (named)
        {
            if (geometry.Kind is DatabaseGeometryKind.Polygon or DatabaseGeometryKind.MultiPolygon)
            {
                reversals = [];
                geometry = GeoJsonRings.Orient(geometry, reversals, restore: false);
            }
            writer.WriteStartObject();
            writer.WriteString("type", GeometryText.Name(geometry.Kind));
            writer.WritePropertyName(collection ? "geometries" : "coordinates");
        }
        writer.WriteStartArray();
        foreach (var point in geometry.Coordinates)
        {
            if (geometry.Kind == DatabaseGeometryKind.LineString) { writer.WriteStartArray(); }
            writer.WriteNumberValue(point.X);
            writer.WriteNumberValue(point.Y);
            if (geometry.Kind == DatabaseGeometryKind.LineString) { writer.WriteEndArray(); }
        }
        foreach (var part in geometry.Parts) { WriteShape(writer, part, collection); }
        writer.WriteEndArray();
        if (reversals is { Count: > 0 })
        {
            writer.WriteStartArray("cohesion:reversedRings");
            foreach (int index in reversals) { writer.WriteNumberValue(index); }
            writer.WriteEndArray();
        }
        if (named) { writer.WriteEndObject(); }
    }
}
