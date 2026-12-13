using System;

using Xunit;

namespace Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

internal sealed class PostingQueryLongFactAttribute : FactAttribute
{
    public PostingQueryLongFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("COHESION_POSTING_QUERY_LONG") != "1")
        {
            Skip = "Set COHESION_POSTING_QUERY_LONG=1 to evaluate the 200,000-document corpus.";
        }
    }
}
