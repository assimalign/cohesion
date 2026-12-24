using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

internal sealed record DocumentField(IOrmTypeMember Member, string Name, IOrmEntityNavigation? Reference = null, object? DiscriminatorValue = null)
{
    public override string ToString() => Reference is { IsCollection: true } ? $"{Name}[]"
        : DiscriminatorValue is null ? Name : $"{Name} = {DiscriminatorValue}";
}

internal sealed class DocumentCollection
{
    public DocumentCollection(IOrmEntityType entity, string name, IReadOnlyList<DocumentField> fields)
    {
        Entity = entity;
        Name = name;
        Fields = fields;
        Key = [.. entity.Key.Select(part => fields.First(field => field.Member == part || field.Reference == part))];
    }

    public IOrmEntityType Entity { get; }

    public string Name { get; }

    public IReadOnlyList<DocumentField> Fields { get; }

    public IReadOnlyList<DocumentField> Key { get; }

    public override string ToString()
        => $"{Name} {{ {string.Join(", ", Fields)} }} key ({string.Join(", ", Key.Select(field => field.Name))})";
}
