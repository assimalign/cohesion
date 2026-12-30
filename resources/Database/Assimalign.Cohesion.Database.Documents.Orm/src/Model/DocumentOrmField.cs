using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Describes a field in the documents of an entity.
/// </summary>
public sealed class DocumentOrmField : IOrmStoreMember
{
    internal DocumentOrmField(string name, IOrmEntityMember? member, DocumentOrmNavigation? navigation = null)
    {
        Name = name;
        Member = member;
        Navigation = navigation;
    }

    /// <summary>
    /// Gets where the documents have the field, such as <c>info.surname</c>.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the member of the entity that the field stores, such as <c>Info.Surname</c>. It is the navigation for a reference
    /// without a property, and <see langword="null"/> for a discriminator without one.
    /// </summary>
    public IOrmEntityMember? Member { get; }

    /// <summary>
    /// Gets the navigation whose related key the field has, or <see langword="null"/> for any other value.
    /// </summary>
    public DocumentOrmNavigation? Navigation { get; internal set; }

    /// <inheritdoc />
    public override string ToString() => Navigation is { IsCollection: true } ? $"{Name}[]" : Name;
}
