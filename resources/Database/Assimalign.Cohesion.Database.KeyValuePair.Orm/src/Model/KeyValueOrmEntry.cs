using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm;

/// <summary>
/// Describes the entries that store an entity.
/// </summary>
public sealed class KeyValueOrmEntry : IOrmStoreObject
{
    internal KeyValueOrmEntry(string keyPattern, KeyValueOrmEntity entity, IReadOnlyList<KeyValueOrmProperty> properties)
    {
        KeyPattern = keyPattern;
        Entity = entity;
        Properties = properties;
    }

    /// <summary>
    /// Gets how the key of an entry is written, such as <c>carts/{id}/items/{sku}</c>. A parent comes before its children.
    /// </summary>
    public string KeyPattern { get; }

    /// <summary>
    /// Gets the entity.
    /// </summary>
    public KeyValueOrmEntity Entity { get; }

    /// <summary>
    /// Gets the property of each value in the JSON object of an entry, in the order of <c>Values</c>.
    /// </summary>
    public IReadOnlyList<KeyValueOrmProperty> Properties { get; }

    string IOrmStoreObject.Name => KeyPattern;

    IReadOnlyList<IOrmStoreMember> IOrmStoreObject.Members => Properties;

    /// <inheritdoc />
    public override string ToString() => $"{KeyPattern} = {{ {string.Join(", ", Properties)} }}";
}
