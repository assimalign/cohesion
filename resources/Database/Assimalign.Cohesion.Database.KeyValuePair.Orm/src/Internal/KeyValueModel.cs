using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

internal sealed record KeyValueModel(IOrmModel Model, IReadOnlyList<KeyValueEntry> Entries, IReadOnlyDictionary<Type, EntityMap> Maps) : IOrmModel
{
    public IReadOnlyList<IOrmType> Types => Model.Types;

    public IReadOnlyList<IOrmEntityType> Entities => Model.Entities;

    public IReadOnlyList<IOrmEntityNavigation> Relationships => Model.Relationships;

    public override string ToString() => string.Join(Environment.NewLine, Entries);
}
