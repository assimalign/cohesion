using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class OrmModel : IOrmModel
{
    public OrmModel(IEnumerable<IOrmEntity> entities, IEnumerable<IOrmEntityNavigation> relationships)
    {
        Entities = [.. entities];
        Relationships = [.. relationships];
    }

    public IReadOnlyList<IOrmEntity> Entities { get; }

    public IReadOnlyList<IOrmEntityNavigation> Relationships { get; }

    // The database decides what stores the entities.
    public IReadOnlyList<IOrmStoreObject> StoreObjects => [];
}
