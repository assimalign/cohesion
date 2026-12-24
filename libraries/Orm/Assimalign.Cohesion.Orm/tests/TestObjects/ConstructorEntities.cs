using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm.Tests;

[OrmEntity]
internal partial class NumberedEntity
{
    private readonly int _number;

    public NumberedEntity(int number)
    {
        _number = number;
    }

    public int Id { get; set; }

    public int Number => _number;
}

[OrmEntity]
internal sealed partial class FixedNumberEntity : NumberedEntity
{
    public FixedNumberEntity()
        : base(1)
    {
    }
}

[OrmEntity]
internal sealed partial class TextNumberEntity : NumberedEntity
{
    public TextNumberEntity()
        : base(1)
    {
    }

    public new string? Number { get; set; }
}

// An invisible setter in a referenced assembly can leave a relationship out of the derived class.
internal sealed class LoosePartEntity : PartEntity, IOrmEntity<LoosePartEntity>
{
    static IReadOnlyList<OrmEntityMember> IOrmEntity<LoosePartEntity>.Members => [new("Id", typeof(int), typeof(int), true)];

    static IReadOnlyList<string> IOrmEntity<LoosePartEntity>.Navigations => [];
}
