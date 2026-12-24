using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests;

[OrmEntity]
internal sealed partial class PostEntity
{
    public Guid Id { get; set; }

    public List<TagEntity>? Tags { get; set; }
}

[OrmEntity]
internal sealed partial class TagEntity
{
    public string Name { get; set; } = string.Empty;

    public List<PostEntity>? Posts { get; set; }
}
