using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

// A discriminator that no property holds has no member.
internal sealed record DocumentField(IOrmTypeMember? Member, string Name, IOrmEntityNavigation? Reference = null, object? DiscriminatorValue = null)
{
    public override string ToString() => Reference is { IsCollection: true } ? $"{Name}[]"
        : DiscriminatorValue is null ? Name : $"{Name} = {DiscriminatorValue}";
}
