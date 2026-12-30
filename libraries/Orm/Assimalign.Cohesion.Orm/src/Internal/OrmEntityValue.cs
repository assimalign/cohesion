using System;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class OrmEntityValue : IOrmEntityMember
{
    public OrmEntityValue(OrmEntityMember member, bool isRequired)
    {
        Name = member.Path;
        Type = member.Type;
        StoredType = member.StoredType;
        IsRequired = isRequired;
    }

    public string Name { get; }

    public Type Type { get; }

    public Type? StoredType { get; }

    public bool IsRequired { get; }
}
