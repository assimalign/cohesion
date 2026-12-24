using System;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

internal sealed record SqlColumn(string Name, string? Type, IOrmTypeMember Value, object? DiscriminatorValue = null)
{
    public Type StoredType => ((IOrmScalarType)Value.Type).StoredType;

    public override string ToString() => (Type is null ? Name : $"{Name} {Type}")
        + (DiscriminatorValue is null ? string.Empty : $" = {DiscriminatorValue}");
}
