using System;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class OrmScalarType : OrmType, IOrmScalarType
{
    public OrmScalarType(OrmModel owner, Type type, Type storedType)
        : base(owner, type)
    {
        StoredType = storedType;
    }

    public Type StoredType { get; }
}
