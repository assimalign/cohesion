using System;
using System.Collections.Immutable;
using System.Linq;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record CatalogNames(ImmutableHashSet<string> Types, ImmutableHashSet<string> Properties,
    ImmutableHashSet<string> Functions)
{
    internal static CatalogNames Empty { get; } = new([], [], []);

    internal ImmutableDictionary<string, ImmutableArray<string>> SystemTypes { get; init; } =
        ImmutableDictionary.Create<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase);

    internal bool IsSystemType(string schema, string name) => SystemTypes.TryGetValue(schema, out var types)
        && types.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal bool IsQualifiedSystemType(string name)
    {
        int dot = name.IndexOf('.');
        return dot > 0 && IsSystemType(name[..dot], name[(dot + 1)..]);
    }
}
