using System;

namespace Assimalign.Cohesion.Orm.Internal;

internal abstract class OrmType : IOrmType
{
    public OrmType(OrmModel owner, Type type)
    {
        Owner = owner;
        Type = type;
    }

    public OrmModel Owner { get; }

    public Type Type { get; }

    public IOrmModel Model => Owner.Current;
}
