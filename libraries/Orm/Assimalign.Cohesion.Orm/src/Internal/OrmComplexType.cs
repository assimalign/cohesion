using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm.Internal;

internal class OrmComplexType : OrmType, IOrmComplexType
{
    public OrmComplexType(OrmModel owner, Type type, IReadOnlyList<IOrmTypeMember> members)
        : base(owner, type)
    {
        Members = members;
    }

    public IReadOnlyList<IOrmTypeMember> Members { get; protected set; }
}
