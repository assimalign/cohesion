using System;

using Xunit;

namespace Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

internal sealed class HnswLongRecallTheoryAttribute : TheoryAttribute
{
    public HnswLongRecallTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("COHESION_HNSW_LONG_RECALL") != "1")
        {
            Skip = "Set COHESION_HNSW_LONG_RECALL=1 to build the 50,000-vector graph.";
        }
    }
}
