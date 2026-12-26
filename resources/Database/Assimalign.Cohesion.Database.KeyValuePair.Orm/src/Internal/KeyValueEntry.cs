using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

internal sealed record KeyValueEntry(IOrmEntityType Entity, string Segment, string Prefix, string Key, IReadOnlyList<KeyValueProperty> Properties)
{
    // Placeholder names do not distinguish keys, even when they share a segment with literal text.
    public string GetPlace()
        => string.Join("{}", Prefix.Split('{').Select(static (part, index) => index == 0 ? part : part[(part.IndexOf('}') + 1)..]));

    public override string ToString() => $"{Key} = {{ {string.Join(", ", Properties)} }}";
}
