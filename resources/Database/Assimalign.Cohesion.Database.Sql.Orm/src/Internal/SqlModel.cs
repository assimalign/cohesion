using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

internal sealed record SqlModel(IOrmModel Model, IReadOnlyList<SqlTable> Tables, IReadOnlyDictionary<Type, SqlEntityMap> Maps) : IOrmModel
{
    public IReadOnlyList<IOrmType> Types => Model.Types;

    public IReadOnlyList<IOrmEntityType> Entities => Model.Entities;

    public IReadOnlyList<IOrmEntityNavigation> Relationships => Model.Relationships;

    public override string ToString() => string.Join(Environment.NewLine, Tables);
}
