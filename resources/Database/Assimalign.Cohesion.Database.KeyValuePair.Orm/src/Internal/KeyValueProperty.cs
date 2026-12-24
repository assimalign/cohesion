using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

internal sealed record KeyValueProperty(IOrmTypeMember Value, string Name, object? DiscriminatorValue)
{
    public override string ToString() => DiscriminatorValue is null ? Name : $"{Name} = {DiscriminatorValue}";
}
