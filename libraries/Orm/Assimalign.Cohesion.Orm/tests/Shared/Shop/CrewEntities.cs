using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

// Only one crew can have the name.
[OrmEntity]
internal sealed partial class CrewEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<MemberEntity>? Members { get; set; }
}

// It needs a crew.
[OrmEntity]
internal sealed partial class MemberEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Motto { get; set; }

    public byte[]? Photo { get; set; }

    public int CrewId { get; set; }

    public CrewEntity? Crew { get; set; }

    public MemberEntity? Mentor { get; set; }

    public List<MemberEntity>? Mentored { get; set; }

    public BadgeEntity? Badge { get; set; }
}

// Only one badge can belong to a member.
[OrmEntity]
internal sealed partial class BadgeEntity
{
    public string Code { get; set; } = string.Empty;

    public int? MemberId { get; set; }

    public MemberEntity? Member { get; set; }
}
