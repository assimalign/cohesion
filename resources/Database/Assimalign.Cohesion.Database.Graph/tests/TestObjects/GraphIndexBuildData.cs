using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

/// <summary>
/// Nodes whose index has more than two batches of eight leaves.
/// </summary>
internal static class GraphIndexBuildData
{
    // Upper case keeps the values apart from the lower case text that the tests search for.
    private static readonly string _value = GraphTextIndexTests.UniqueAscii(1024).ToUpperInvariant();

    internal static int NodeCount(bool text) => text ? 4 : 200;

    internal static int EntryCount(bool text) => text ? 4 * 1022 : 200;

    /// <summary>
    /// Inserts <c>:N</c> nodes with the keys from 1000 on and a long value of <c>p</c>.
    /// </summary>
    internal static async Task InsertAsync(GraphDatabaseSession session, bool text, CancellationToken token)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["keys"] = Enumerable.Range(1000, NodeCount(text)).Select(key => (object?)(long)key).ToArray(),
            ["value"] = text ? _value : _value[..300],
        };
        await session.ExecuteAsync("FOR k IN $keys INSERT (:N {k:k,p:$value})", parameters, token);
    }
}
