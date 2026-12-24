namespace Assimalign.Cohesion.Orm.KeyValuePair.Internal;

internal sealed record KeyValueProperty(IOrmTypeMember Value, string Name, object? DiscriminatorValue)
{
    public override string ToString() => DiscriminatorValue is null ? Name : $"{Name} = {DiscriminatorValue}";
}
