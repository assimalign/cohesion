using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm.Documents.Internal;

internal sealed record DocumentModel(IOrmModel Model, IReadOnlyList<DocumentCollection> Collections) : IOrmModel
{
    public IReadOnlyList<IOrmType> Types => Model.Types;

    public IReadOnlyList<IOrmEntityType> Entities => Model.Entities;

    public IReadOnlyList<IOrmEntityNavigation> Relationships => Model.Relationships;

    public override string ToString() => string.Join(Environment.NewLine, Collections);
}
