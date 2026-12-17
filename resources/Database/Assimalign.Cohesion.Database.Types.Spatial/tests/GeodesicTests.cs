using System;
using System.Globalization;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class GeodesicTests
{
    private readonly ITestOutputHelper _output;

    public GeodesicTests(ITestOutputHelper output) => _output = output;

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - WGS84 inverse reproduces the full short geodesic dataset")]
    public void Distance_PublishedGeodesics_ShouldMeetNanometreBound()
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "TestObjects", "GEODESICS.tsv"));
        var errors = rows.Skip(1).Select(line =>
        {
            var fields = line.Split('\t');
            double Degrees(int index) => double.Parse(fields[index], CultureInfo.InvariantCulture);
            var a = new DatabaseCoordinate(Degrees(1), Degrees(0));
            var b = new DatabaseCoordinate(Degrees(3), Degrees(2));
            decimal expected = decimal.Parse(fields[4], CultureInfo.InvariantCulture);
            decimal forward = Metres(Wgs84Geography.Distance(a, b));
            decimal reverse = Metres(Wgs84Geography.Distance(b, a));
            Math.Abs(reverse - expected).ShouldBeLessThanOrEqualTo(15e-9m, line);
            return Math.Abs(forward - expected);
        }).ToArray();

        errors.Length.ShouldBe(10_000);
        decimal maximum = errors.Max();
        int row = Array.IndexOf(errors, maximum) + 1;
        decimal median = errors.Order().Skip(4999).Take(2).Average();
        _output.WriteLine($"Largest error {maximum:G} m at row {row}, mean {errors.Average():G} m, median {median:G} m");
        maximum.ShouldBeLessThanOrEqualTo(15e-9m, $"Reference row {row}");

        // These published distances range from 5 m to just over 20,000 km.
        // A direct decimal cast drops low bits. Divide the significand by the
        // exact power of two before comparing with the original decimal text.
        static decimal Metres(double distance)
        {
            distance.ShouldBeInRange(5, 20_004_000);
            long bits = BitConverter.DoubleToInt64Bits(distance);
            long mantissa = (bits & ((1L << 52) - 1)) | (1L << 52);
            return (decimal)mantissa / (1L << (52 - Math.ILogB(distance)));
        }
    }

    // Equator strips from GeodTest-short.dat, columns 1, 4, 5 and 10, rows 2, 3001, 4033, 6035 and 6022.
    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Spheroidal areas reproduce published geodesic strips")]
    [InlineData(63.758775485865, 25.17974033943720596, 107.504991932891908801, 64201492089310.286611)]
    [InlineData(19.707097385334, 19.707739582810256591, .000260256428101053, 61926933.089677)]
    [InlineData(89.990182591271, 38.269091925182910383, 164.672704972959779347, 116657277406387.144611)]
    [InlineData(52.781726259272, 29.19594116808972786, 179.99639355004325917, 127512588369840.94174)]
    [InlineData(7.952116551356, 2.043781153622636547, 179.999508842273440637, 127512602185605.283633)]
    public void Area_GeodesicToEquator_ShouldIntegrateStrip(double lat1, double lat2, double longitude, double squareMetres)
    {
        // Split the equator because a near-antipodal shortest path can leave it.
        var shape = DatabaseGeography.Parse(FormattableString.Invariant(
            $"POLYGON((0 0,0 {lat1},{longitude} {lat2},{longitude} 0,{longitude / 2} 0,0 0))"));
        Wgs84Geography.Area(shape).ShouldBe(squareMetres, 0.5);
    }
}
