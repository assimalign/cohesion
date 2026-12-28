using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

[assembly: OrmEntity(typeof(Draft))]

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

// An application model that does not know which version it is.
internal sealed class Draft
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Text { get; set; }
}

internal sealed partial class DraftEntity
{
    public int Version { get; set; }
}
