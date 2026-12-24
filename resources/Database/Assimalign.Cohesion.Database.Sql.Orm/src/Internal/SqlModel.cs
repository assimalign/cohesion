using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm.Sql.Internal;

internal sealed record SqlModel(IOrmModel Model, IReadOnlyList<SqlTable> Tables) : IOrmModel
{
    public IReadOnlyList<IOrmType> Types => Model.Types;

    public IReadOnlyList<IOrmEntityType> Entities => Model.Entities;

    public IReadOnlyList<IOrmEntityNavigation> Relationships => Model.Relationships;

    public override string ToString() => string.Join(Environment.NewLine, Tables);
}
