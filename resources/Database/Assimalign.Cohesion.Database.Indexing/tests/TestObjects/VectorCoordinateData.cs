using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

internal static class VectorCoordinateData
{
    internal enum CoordinateRange { MixedExponents, Subnormal, NearMaximum }

    internal static DatabaseVector Generate(Random random, int dimension, CoordinateRange range = CoordinateRange.MixedExponents)
    {
        var coordinates = new float[dimension];
        for (int index = 0; index < dimension; index++)
        {
            int magnitude;
            switch (range)
            {
                case CoordinateRange.Subnormal:
                    magnitude = random.Next(1, 1 << 23);
                    break;
                case CoordinateRange.NearMaximum:
                    magnitude = 0x7f7f_ffff - random.Next(1 << 20);
                    break;
                default:
                    // Mix similar magnitudes (sensitive to addition order) with widely separated exponents.
                    int exponent = index % 5 == 0 ? random.Next(255) : random.Next(109, 145);
                    magnitude = (exponent << 23) | random.Next(1 << 23);
                    break;
            }
            int bits = random.Next(2) == 0 ? magnitude : magnitude | int.MinValue;
            coordinates[index] = BitConverter.Int32BitsToSingle(bits);
        }
        return DatabaseVector.Create(coordinates);
    }
}
