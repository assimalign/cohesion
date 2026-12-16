using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Client.Internal;

internal static class GraphRequestEncoder
{
    internal static GraphProtocolExecuteMessage Create(string statement, IReadOnlyDictionary<string, object?>? parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statement);
        var encoded = new Dictionary<string, byte[]>(parameters?.Count ?? 0);
        if (parameters is not null)
        {
            foreach ((string name, object? value) in parameters)
            {
                encoded.Add(name, GraphValueCodec.Encode(value));
            }
        }
        return new GraphProtocolExecuteMessage(statement, encoded);
    }
}

