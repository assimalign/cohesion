using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

public sealed class SpatialCodecTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Types] - Spatial formats preserve structure, empty members and coordinate bits")]
    [InlineData("POINT(5E-324 -1.2345678901234567)")]
    [InlineData("LINESTRING(-180 -90,0 0,180 90)")]
    [InlineData("POLYGON((0 0,5 0,5 5,0 0),(2 1,3 2,3 1,2 1))")]
    [InlineData("MULTIPOINT((1 2),EMPTY,(3 4))")]
    [InlineData("MULTILINESTRING(EMPTY,(1 2,3 4))")]
    [InlineData("MULTIPOLYGON(((1 1,2 1,2 2,1 1)),EMPTY)")]
    [InlineData("GEOMETRYCOLLECTION(POINT EMPTY,GEOMETRYCOLLECTION(POINT(1 2),LINESTRING(3 4,5 6)))")]
    [InlineData("GEOMETRYCOLLECTION(POINT EMPTY,MULTIPOINT(EMPTY))")]
    [InlineData("POINT EMPTY")]
    [InlineData("LINESTRING EMPTY")]
    [InlineData("POLYGON EMPTY")]
    [InlineData("MULTIPOINT EMPTY")]
    [InlineData("MULTILINESTRING EMPTY")]
    [InlineData("MULTIPOLYGON EMPTY")]
    [InlineData("GEOMETRYCOLLECTION EMPTY")]
    public void Parse_AllShapes_ShouldRoundTripAcrossFormats(string text)
    {
        DatabaseGeometry.TryParse(text, out var parsed).ShouldBeTrue();
        var value = parsed.ShouldNotBeNull();
        value.ToString().ShouldBe(text);
        var wkb = value.ToWkb();
        var fromText = DatabaseGeometry.Parse(DatabaseGeometry.FromWkb(wkb).ToWkt());
        var fromJson = DatabaseGeometry.FromGeoJson(fromText.ToGeoJson());
        fromJson.ShouldBe(value);
        fromJson.GetHashCode().ShouldBe(value.GetHashCode());
        fromJson.ToWkb().ShouldBe(wkb);
        fromJson.ToGeoJson().ShouldBe(value.ToGeoJson());

        var tagged = DatabaseGeometry.Parse("SRID=4326;" + text);
        DatabaseGeometry.Parse(tagged.ToString()).ShouldBe(tagged);
        DatabaseGeometry.FromWkb(tagged.ToWkb(true)).ShouldBe(tagged);
        DatabaseGeometry.FromWkb(BigEndian(tagged.ToWkb(true))).ShouldBe(tagged);
        DatabaseGeometry.FromWkb(BigEndian(wkb)).ShouldBe(value);
        DatabaseGeometry.FromGeoJson(tagged.ToGeoJson(), 4326).ShouldBe(tagged);
        var geography = DatabaseGeography.Parse(text);
        geography.Srid.ShouldBe(4326);
        geography.Geometry.ShouldBe(tagged);
        DatabaseGeography.FromWkb(wkb).ShouldBe(geography);
        DatabaseGeography.FromWkb(BigEndian(geography.ToWkb(true))).ShouldBe(geography);
        DatabaseGeography.Parse(geography.ToString()).ShouldBe(geography);
        DatabaseGeography.FromGeoJson(geography.ToGeoJson()).ShouldBe(geography);
        DatabaseValueCodec.DecodeComponent(DatabaseValueCodec.EncodeComponent(geography)).ShouldBe(geography);
        DatabaseValueCodec.DecodeComponent(DatabaseValueCodec.EncodeComponent(tagged)).ShouldBe(tagged);

        for (int i = 0; i < wkb.Length; i++)
        {
            Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromWkb(wkb.AsSpan(0, i)));
        }
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromWkb([.. wkb, 0]));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - EWKB flags, mixed endianness and explicit SRIDs are checked at every header")]
    public void FromWkb_MixedEndianCollection_ShouldInheritAndCheckSrid()
    {
        const string little = "0101000020E6100000000000000000F03F0000000000000040";
        const string big = "0020000001000010E63FF00000000000004000000000000000";
        var point = DatabaseGeometry.Parse("SRID=4326;POINT(1 2)");
        Convert.ToHexString(point.ToWkb(true)).ShouldBe(little);
        DatabaseGeometry.FromWkb(Convert.FromHexString(big)).ShouldBe(point);
        const string root = "0107000020E610000002000000";
        var collection = DatabaseGeometry.FromWkb(Convert.FromHexString(root + big + little));
        collection.Parts[1].ShouldBe(point);
        collection.Parts[0].ShouldBe(point);
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromWkb(Convert.FromHexString(
            root + big.Replace("10E6", "10E7") + little))).Message.ShouldStartWith("CK02013");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Spatial tags, typed reads and skips retain adjacent components")]
    public void AppendGeometry_CompositeKey_ShouldPreserveBoundaries()
    {
        var g = DatabaseGeometry.Parse("SRID=3857;MULTIPOINT(0 0,1 1)");
        var h = DatabaseGeography.Parse("SRID=0;POINT(1 2)");
        var bytes = new DatabaseKeyWriter().AppendGeometry(g).AppendGeography(h).AppendInt32(17).ToArray();
        bytes[0].ShouldBe((byte)22);
        var reader = new DatabaseKeyReader(bytes);
        reader.ReadGeometry().ShouldBe(g);
        reader.PeekType().ShouldBe((DatabaseType)23);
        reader.ReadGeography().ShouldBe(h);
        reader.ReadInt32().ShouldBe(17);
        reader = new DatabaseKeyReader(bytes);
        reader.Skip();
        reader.Skip();
        reader.ReadInt32().ShouldBe(17);
        reader.IsAtEnd.ShouldBeTrue();
        foreach (var type in new[] { DatabaseType.Geometry, DatabaseType.Geography })
        {
            new DatabaseTypeInfo(type).Type.ShouldBe(type);
            Should.Throw<DatabaseTypeException>(() => new DatabaseTypeInfo(type, 1));
            Should.Throw<DatabaseTypeException>(() => new DatabaseTypeInfo(DatabaseType.Array, elementType: new(type)));
        }
        RefuseCell([22, 1, 1, 0]);
        RefuseCell([23, .. g.ToWkb(true)]);
        RefuseCell([23, .. DatabaseGeometry.Parse("POINT(0 91)").ToWkb(true)]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Construction copies storage and refuses invalid trees and ordinates")]
    public void Create_CallerStorage_ShouldBeImmutableAndValidated()
    {
        DatabaseCoordinate[] points = [new(-0.0, 2)];
        var p = DatabaseGeometry.Create(DatabaseGeometryKind.Point, points);
        DatabaseGeometry[] children = [p];
        var multi = DatabaseGeometry.Create(DatabaseGeometryKind.MultiPoint, parts: children);
        points[0] = new(3, 4);
        children[0] = multi;
        multi.ToWkt().ShouldBe("MULTIPOINT((0 2))");
        Should.Throw<DatabaseTypeException>(() => new DatabaseCoordinate(double.NaN, 1));
        Should.Throw<DatabaseTypeException>(() => new DatabaseCoordinate(0, double.NegativeInfinity));
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.Create(DatabaseGeometryKind.Point, [new(0, 0), new(1, 1)]));
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.Create((DatabaseGeometryKind)0));
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [p]));
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.Create(DatabaseGeometryKind.MultiPoint, parts: [p], srid: 1));
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.Create(DatabaseGeometryKind.Point, srid: -1));
        var incomplete = DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [new(1, 2)]);
        var writer = new DatabaseKeyWriter().AppendNull();
        Should.Throw<DatabaseTypeException>(() => writer.AppendGeometry(incomplete));
        writer.Length.ShouldBe(1);
        Should.Throw<DatabaseTypeException>(() => incomplete.ToWkt());
        Should.Throw<DatabaseTypeException>(() => incomplete.ToGeoJson());
        DatabaseGeography.TryParse("POINT(181 0)", out _).ShouldBeFalse();
        DatabaseGeography.TryParse("POINT(-180 90)", out _).ShouldBeTrue();
        var extreme = DatabaseGeometry.Parse("POINT(1.7976931348623157E308 -5E-324)");
        DatabaseGeometry.FromGeoJson(extreme.ToGeoJson()).ShouldBe(extreme);
        DatabaseGeometry.Parse(extreme.ToWkt()).ShouldBe(extreme);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Longitude, latitude and geographic SRIDs are validated recursively")]
    [InlineData("POINT(-180.1 1)")]
    [InlineData("GEOMETRYCOLLECTION(MULTIPOINT((1 0),(2 -91)))")]
    [InlineData("LINESTRING(180 90,0 90.0000001)")]
    [InlineData("SRID=3857;POINT EMPTY")]
    public void Parse_InvalidGeography_ShouldRefuseAllEncodings(string text)
    {
        var geometry = DatabaseGeometry.Parse(text);
        Should.Throw<DatabaseTypeException>(() => DatabaseGeography.Parse(text)).Message.ShouldStartWith("CK02014");
        Should.Throw<DatabaseTypeException>(() => DatabaseGeography.FromWkb(geometry.ToWkb(true)));
        if (geometry.Srid == 0) { Should.Throw<DatabaseTypeException>(() => DatabaseGeography.FromGeoJson(geometry.ToGeoJson())); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Z and M are distinct from syntax errors")]
    [InlineData("POINT Z EMPTY")]
    [InlineData("pointm(1 2 3)")]
    [InlineData("MULTIPOLYGON ZM EMPTY")]
    [InlineData("LINESTRING(0 0,1 2 3)")]
    [InlineData("GEOMETRYCOLLECTION(POINT(1 2 3 4))")]
    public void Parse_UnsupportedDimensions_ShouldReportDimension(string text)
    {
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.Parse(text)).Message.ShouldStartWith("CK02010");
        foreach (uint code in new uint[] { 0x80000001, 0x40000001, 0xe0000001, 1001, 2001, 3001 })
        {
            byte[] header = new byte[5];
            header[0] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(1), code);
            Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromWkb(header)).Message.ShouldStartWith("CK02010");
        }
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromGeoJson(
            """{"type":"MultiPoint","coordinates":[[1,2,3]]}"""u8)).Message.ShouldStartWith("CK02010");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Malformed text must fail as a whole")]
    [InlineData("")]
    [InlineData("POINT()")]
    [InlineData("POINT(1)")]
    [InlineData("POINT(1 2,3 4)")]
    [InlineData("POINT(1 2)extra")]
    [InlineData("POINT(1E999 0)")]
    [InlineData("POINT(NaN NaN)")]
    [InlineData("POINT(1-2)")]
    [InlineData("POINT(1 2")]
    [InlineData("SRID=;POINT EMPTY")]
    [InlineData("SRID=-1;POINT EMPTY")]
    [InlineData("BOX(0 0,1 1)")]
    [InlineData("LINESTRING(1 1)")]
    [InlineData("POLYGON((0 0,1 1,0 0))")]
    [InlineData("POLYGON((0 0,1 0,1 1,0 1))")]
    [InlineData("POLYGON(EMPTY)")]
    [InlineData("MULTIPOINT(POINT(1 2))")]
    [InlineData("GEOMETRYCOLLECTION(1 2)")]
    [InlineData("GEOMETRYCOLLECTION(POINT EMPTY,)")]
    public void TryParse_InvalidText_ShouldFail(string text)
    {
        DatabaseGeometry.TryParse(text, out var bad).ShouldBeFalse();
        bad.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Incorrect binary type, order, counts, coordinates and child kinds are rejected")]
    [InlineData("02FFFFFFFF")]
    [InlineData("01FF000000")]
    [InlineData("0100000000")]
    [InlineData("0101000010")]
    [InlineData("0102000000FFFFFFFF")]
    [InlineData("010200000000000100")]
    [InlineData("0107000000FFFFFFFF")]
    [InlineData("01030000000100000000000000")]
    [InlineData("010400000001000000010200000000000000")]
    [InlineData("010500000001000000010300000000000000")]
    [InlineData("010600000001000000010700000000000000")]
    [InlineData("0101000000000000000000F87F0000000000000000")]
    [InlineData("0101000000000000000000F07F0000000000000000")]
    public void FromWkb_CorruptBinary_ShouldRejectReadAndSkip(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromWkb(bytes));
        RefuseCell([22, .. bytes]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - GeoJSON follows the right-hand rule and restores the exact source winding")]
    public void ToGeoJson_ReversedRings_ShouldPreserveVertexOrderOnRead()
    {
        const string input = "POLYGON((0 0,0 4,4 4,4 0,0 0),(1 1,2 1,2 2,1 1))";
        const string coordinates = "[[[0,0],[4,0],[4,4],[0,4],[0,0]],[[1,1],[2,2],[2,1],[1,1]]]";
        var polygon = DatabaseGeometry.Parse(input);
        var bytes = polygon.ToGeoJson();
        Encoding.UTF8.GetString(bytes).ShouldBe(
            $$"""{"type":"Polygon","coordinates":{{coordinates}},"cohesion:reversedRings":[0,1]}""");
        DatabaseGeometry.FromGeoJson(bytes).ShouldBe(polygon);
        var canonical = DatabaseGeometry.Parse("POLYGON((0 0,4 0,4 4,0 4,0 0),(1 1,2 2,2 1,1 1))");
        Encoding.UTF8.GetString(canonical.ToGeoJson()).ShouldBe($$"""{"type":"Polygon","coordinates":{{coordinates}}}""");
        var multi = DatabaseGeometry.Create(DatabaseGeometryKind.MultiPolygon, parts: [canonical, polygon]);
        var collection = DatabaseGeometry.Create(DatabaseGeometryKind.GeometryCollection, parts: [multi, polygon]);
        Encoding.UTF8.GetString(collection.ToGeoJson()).ShouldContain("\"cohesion:reversedRings\":[2,3]");
        DatabaseGeometry.FromGeoJson(collection.ToGeoJson()).ShouldBe(collection);

        var tiny = DatabaseGeometry.Parse("POLYGON((0 0,0 0,0 5E-324,5E-324 0,0 0,0 0))");
        Encoding.UTF8.GetString(tiny.ToGeoJson()).ShouldContain("\"cohesion:reversedRings\":[0]");
        DatabaseGeometry.FromGeoJson(tiny.ToGeoJson()).ShouldBe(tiny);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - GeoJSON requires a complete two-dimensional geometry object")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"type":"Feature","geometry":null}""")]
    [InlineData("""{"type":"Point","coordinates":[1,2]}{}""")]
    [InlineData("""{"type":"point","coordinates":[1,2]}""")]
    [InlineData("""{"type":"Point","coordinates":[1,null]}""")]
    [InlineData("""{"type":"Point","coordinates":[1,2],"bbox":[1,2,3]}""")]
    [InlineData("""{"type":"Point","coordinates":[1,2],"bbox":[1,2,3,4,5,6]}""")]
    [InlineData("""{"type":"Point","coordinates":[1,2]""")]
    [InlineData("""{"type":"Point","coordinates":[1,1e400]}""")]
    [InlineData("""{"type":"Point","type":"Point","coordinates":[]}""")]
    [InlineData("""{"type":"Point","coordinates":[1,2],"coordinates":[]}""")]
    [InlineData("""{"type":"Point","coordinates":[],"geometries":[]}""")]
    [InlineData("""{"type":"Polygon","coordinates":[[]]}""")]
    [InlineData("""{"type":"Point","coordinates":[1,2],"cohesion:reversedRings":[]}""")]
    [InlineData("""{"type":"Polygon","coordinates":[],"cohesion:reversedRings":[0]}""")]
    [InlineData("""{"type":"Polygon","coordinates":[[[1,1],[1,2],[2,2],[1,1]]],"cohesion:reversedRings":[0,0]}""")]
    [InlineData("""{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,1]]]}""")]
    [InlineData("""{"type":"MultiLineString","coordinates":[[1,2]]}""")]
    [InlineData("""{"type":"GeometryCollection","coordinates":[]}""")]
    [InlineData("""{"type":"GeometryCollection","geometries":[[]]}""")]
    public void FromGeoJson_InvalidObject_ShouldFail(string json)
    {
        Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromGeoJson(Encoding.UTF8.GetBytes(json)));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Spatial readers enforce inclusive cumulative point, part and depth limits")]
    public void Read_AtAndOverLimits_ShouldApplyTheSameBudget()
    {
        DatabaseGeometry.FromGeoJson("""{"coordinates":[1,2],"extra":{},"type":"Point"}"""u8).ToWkt().ShouldBe("POINT(1 2)");
        var line = DatabaseGeometry.Create(DatabaseGeometryKind.LineString, new DatabaseCoordinate[65536]);
        var members = DatabaseGeometry.Create(DatabaseGeometryKind.MultiPoint,
            parts: Enumerable.Repeat(DatabaseGeometry.Parse("POINT EMPTY"), 4096).ToArray());
        var nested = DatabaseGeometry.Parse("POINT(0 0)");
        for (int i = 1; i < 32; i++) { nested = DatabaseGeometry.Create(DatabaseGeometryKind.GeometryCollection, parts: [nested]); }
        foreach (var limit in new[] { line, members, nested })
        {
            DatabaseGeometry.Parse(limit.ToString()).ShouldBe(limit);
            DatabaseGeometry.FromWkb(limit.ToWkb()).ShouldBe(limit);
            DatabaseGeometry.FromGeoJson(limit.ToGeoJson()).ShouldBe(limit);
            Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.Create(DatabaseGeometryKind.GeometryCollection,
                parts: [limit, DatabaseGeometry.Parse("POINT(1 2)")])).Message.ShouldStartWith("CK02011");
            Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.Parse($"GEOMETRYCOLLECTION({limit},POINT(1 2))"))
                .Message.ShouldStartWith("CK02011");
            byte[] outer = [1, 7, 0, 0, 0, 2, 0, 0, 0, .. limit.ToWkb(), .. DatabaseGeometry.Parse("POINT(1 2)").ToWkb()];
            Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromWkb(outer)).Message.ShouldStartWith("CK02011");
            byte[] json = [.. """{"type":"GeometryCollection","geometries":["""u8.ToArray(), .. limit.ToGeoJson(),
                .. """,{"type":"Point","coordinates":[1,2]}]}"""u8.ToArray()];
            Should.Throw<DatabaseTypeException>(() => DatabaseGeometry.FromGeoJson(json)).Message.ShouldStartWith("CK02011");
        }
    }

    private static void RefuseCell(byte[] bytes)
    {
        Should.Throw<DatabaseTypeException>(() => DatabaseValueCodec.DecodeComponent(bytes));
        Should.Throw<DatabaseTypeException>(() => new DatabaseKeyReader(bytes).Skip());
    }

    // Independent layout walk reverses each primitive, including every nested header.
    private static byte[] BigEndian(byte[] input)
    {
        byte[] bytes = input.ToArray();
        int offset = 0;
        Shape();
        offset.ShouldBe(bytes.Length);
        return bytes;

        int Word()
        {
            int value = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
            Array.Reverse(bytes, offset, 4);
            offset += 4;
            return value;
        }

        void Positions(int count)
        {
            for (int i = 0; i < count * 2; i++) { Array.Reverse(bytes, offset, 8); offset += 8; }
        }

        void Shape()
        {
            bytes[offset++] = 0;
            int kind = Word();
            if ((kind & 0x20000000) != 0) { Word(); }
            kind &= 255;
            if (kind == 1) { Positions(1); return; }
            int n = Word();
            if (kind == 2) { Positions(n); return; }
            for (int i = 0; i < n; i++)
            {
                if (kind == 3) { Positions(Word()); }
                else { Shape(); }
            }
        }
    }
}
