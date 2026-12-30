using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm;

/// <summary>
/// Describes a property in the JSON object of an entry.
/// </summary>
public sealed class KeyValueOrmProperty : IOrmStoreMember
{
    internal KeyValueOrmProperty(string name, IOrmEntityMember member, KeyValueOrmNavigation? navigation)
    {
        Name = name;
        Member = member;
        Navigation = navigation;
    }

    /// <summary>
    /// Gets the name of the property in the entry, such as <c>infoSurname</c>.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the member of the entity that the property stores, such as <c>Info.Surname</c>.
    /// </summary>
    public IOrmEntityMember Member { get; }

    /// <summary>
    /// Gets the navigation to the parent when the property repeats the key of it, or <see langword="null"/> for any other value.
    /// </summary>
    public KeyValueOrmNavigation? Navigation { get; }

    /// <inheritdoc />
    public override string ToString() => Name;
}
