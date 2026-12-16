namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// Integer coordinates on one face. Each Hilbert digit orders the quadrants
// 00, 01, 11, 10. The first and last exchange axes, the last also reflects.
internal readonly record struct CellGrid(int Face, int X, int Y, int Level)
{
    internal const int Size = 1 << SpatialCell.MaxLevel;

    internal SpatialCell Encode()
    {
        int x = X, y = Y;
        ulong prefix = (ulong)Face;
        for (int bit = 1 << Level >> 1; bit != 0; bit >>= 1)
        {
            int a = (x & bit) == 0 ? 0 : 1;
            int b = (y & bit) == 0 ? 0 : 1;
            prefix = (prefix << 2) | (uint)((3 * a) ^ b);
            if (b == 0) { (x, y) = a == 0 ? (y, x) : (~y, ~x); }
        }
        return new((2 * prefix + 1) << (2 * (SpatialCell.MaxLevel - Level)));
    }

    internal static CellGrid Decode(SpatialCell cell)
    {
        int level = cell.Level;
        ulong digits = cell.Id >> (2 * (SpatialCell.MaxLevel - level) + 1);
        int x = 0, y = 0;
        for (int bit = 1; bit < 1 << level; bit <<= 1)
        {
            int a = (int)(digits >> 1) & 1;
            int b = a ^ ((int)digits & 1);
            if (b == 0) { (x, y) = a == 0 ? (y, x) : (bit - 1 - y, bit - 1 - x); }
            x += a * bit;
            y += b * bit;
            digits >>= 2;
        }
        return new(cell.Face, x, y, level);
    }
}
