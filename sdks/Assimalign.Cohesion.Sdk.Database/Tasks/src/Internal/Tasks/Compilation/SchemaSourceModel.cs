using System;
using System.Collections.Generic;

using Microsoft.CodeAnalysis;

using Assimalign.Cohesion.Database.Sql.Schema;

namespace Assimalign.Cohesion.Sdk.Database.Tasks.Internal;

internal sealed record SchemaSourceModel(string Name, SqlSchema Declaration,
    IReadOnlyDictionary<string, Location> Locations, Location Anchor)
{
    internal FileLinePositionSpan Locate(string path)
    {
        while (true)
        {
            if (Locations.TryGetValue(path, out var location)) { return location.GetLineSpan(); }
            // A missing column name is addressed by position, for example includedColumns[0].
            int end = path.LastIndexOfAny(['.', '[']);
            if (end < 0) { return Anchor.GetLineSpan(); }
            path = path[..end];
        }
    }
}

internal sealed record SchemaSourceDiagnostic(string Code, string Message, string? File, int Line, int Column);
