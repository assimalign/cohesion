using System;
using System.Numerics;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// Each division for a cell number uses the original dyadic operands. Even
// opposite MaxValue endpoints or a subnormal displacement have exact differences.
internal readonly record struct PlanarAxis(double Min, double Max)
{
    internal int Leaf(double value, double offset = 0)
    {
        if (value < Min || value > Max)
        {
            throw new SpatialException(SpatialErrorCode.OutsideExtent, ErrorMessages.OutsideExtent);
        }
        var grid = Grid(value, offset);
        var low = grid.Integer(Min);
        var width = grid.Integer(Max) - low;
        var position = grid.Integer(value) + grid.Integer(offset) - low;
        if (position.Sign <= 0) { return 0; }
        if (position >= width) { return CellGrid.Size - 1; }
        return (int)((position << SpatialCell.MaxLevel) / width);
    }

    // Round the two ends outwards by dropping low bits with a directed shift.
    internal double Boundary(int index, int level, bool upper)
    {
        var grid = Grid();
        var low = grid.Integer(Min);
        var value = (low << level) + index * (grid.Integer(Max) - low);
        int exponent = grid.Exponent - level;
        int shift = Math.Max(0, Math.Max(-1074 - exponent, (int)BigInteger.Abs(value).GetBitLength() - 53));
        var rounded = upper ? -((-value) >> shift) : value >> shift;
        return Math.ScaleB((double)rounded, exponent + shift);
    }

    // Distance to the unseen part of this axis. Round each inner edge
    // towards the query and omit directions already covered to the extent.
    internal double Outside(double value, int index, int level)
    {
        double left = index <= 1 ? double.PositiveInfinity : value - Boundary(index - 1, level, true);
        double right = index + 2 >= 1 << level ? double.PositiveInfinity : Boundary(index + 2, level, false) - value;
        return Math.Min(left, right);
    }

    private ExactGrid Grid(double value = 0, double offset = 0) =>
        new(Math.Min(Math.Min(ExactGrid.Unit(Min), ExactGrid.Unit(Max)),
            Math.Min(ExactGrid.Unit(value), ExactGrid.Unit(offset))));
}
