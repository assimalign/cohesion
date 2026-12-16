using System;
using System.Diagnostics;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Types;

/// <summary>
/// A finite XY pair in the reference system of its containing geometry.
/// </summary>
[DebuggerDisplay("({X}, {Y})")]
public readonly record struct DatabaseCoordinate
{
    /// <summary>
    /// Creates a coordinate, canonicalizing either sign of zero to positive zero.
    /// </summary>
    /// <param name="x">The horizontal ordinate or longitude.</param>
    /// <param name="y">The vertical ordinate or latitude.</param>
    /// <exception cref="DatabaseTypeException">An ordinate is nonfinite.</exception>
    public DatabaseCoordinate(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialCoordinate);
        }

        X = x == 0 ? 0 : x;
        Y = y == 0 ? 0 : y;
    }

    /// <summary>
    /// Gets the horizontal ordinate or longitude.
    /// </summary>
    public double X { get; }

    /// <summary>
    /// Gets the vertical ordinate or latitude.
    /// </summary>
    public double Y { get; }

    /// <summary>
    /// Formats both ordinates using the WKT number convention.
    /// </summary>
    /// <returns>The invariant coordinate pair.</returns>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{X:R} {Y:R}");
}
