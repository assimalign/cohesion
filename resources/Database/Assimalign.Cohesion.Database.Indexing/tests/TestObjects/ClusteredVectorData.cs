using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

internal static class ClusteredVectorData
{
    internal static (DatabaseVector Query, (ulong EntryReference, DatabaseVector Vector)[] Candidates) Create(int seed, int count)
    {
        const int dimension = 128;
        var random = new Random(seed);
        var centers = new float[8][];
        for (int cluster = 0; cluster < centers.Length; cluster++)
        {
            centers[cluster] = new float[dimension];
            for (int axis = 0; axis < dimension; axis++)
            {
                centers[cluster][axis] = 2 * random.NextSingle() - 1;
            }
        }

        var coordinates = new float[dimension];
        var candidates = new (ulong, DatabaseVector)[count];
        for (int index = 0; index < count; index++)
        {
            float[] center = centers[random.Next(centers.Length)];
            for (int axis = 0; axis < dimension; axis++)
            {
                coordinates[axis] = center[axis] + (random.NextSingle() - 0.5f) / 8;
            }
            candidates[index] = ((ulong)(count - index), DatabaseVector.Create(coordinates));
        }
        return (DatabaseVector.Create(centers[0]), candidates);
    }
}
