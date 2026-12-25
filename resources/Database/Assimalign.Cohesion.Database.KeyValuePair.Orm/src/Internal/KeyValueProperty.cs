using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

internal sealed record KeyValueProperty(IOrmTypeMember Value, string Name)
{
    /// <summary>
    /// Gets the relationship to the parent when the property repeats the key of it.
    /// </summary>
    public IOrmEntityNavigation? Reference { get; init; }

    public override string ToString() => Name;
}
