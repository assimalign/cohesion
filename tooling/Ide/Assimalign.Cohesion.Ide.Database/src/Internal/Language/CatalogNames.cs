using System.Collections.Immutable;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record CatalogNames(ImmutableHashSet<string> Types, ImmutableHashSet<string> Properties,
    ImmutableHashSet<string> Functions)
{
    internal static CatalogNames Empty { get; } = new([], [], []);
}
