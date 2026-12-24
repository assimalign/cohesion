using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class OrmModel : IOrmModel
{
    public OrmModel()
    {
        Current = this;
    }

    public IOrmModel Current { get; set; }

    public IReadOnlyList<IOrmType> Types { get; set; } = [];

    public IReadOnlyList<IOrmEntityType> Entities { get; set; } = [];

    public IReadOnlyList<IOrmEntityNavigation> Relationships { get; set; } = [];

    public void Complete(IEnumerable<IOrmEntityType> entities, IEnumerable<IOrmEntityNavigation> relationships)
    {
        Entities = [.. entities];
        Relationships = [.. relationships];
        Types = [.. Entities.SelectMany(Visit).Distinct()];
    }

    private static IEnumerable<IOrmType> Visit(IOrmType type)
        => type is IOrmComplexType complex
            ? complex.Members.SelectMany(member => Visit(member.Type)).Prepend(type)
            : [type];
}
