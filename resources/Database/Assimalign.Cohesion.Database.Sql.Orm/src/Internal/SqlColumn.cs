using System;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

internal sealed record SqlColumn(string Name, string? Type, IOrmTypeMember Value)
{
    public Type StoredType => ((IOrmScalarType)Value.Type).StoredType;

    public override string ToString() => Type is null ? Name : $"{Name} {Type}";
}
