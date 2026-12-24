using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests;

[OrmEntity]
internal sealed partial record CategoryEntity(int CategoryId, string? Title);

[OrmEntity]
internal sealed partial record ArticleEntity(int Id, int CategoryId, CategoryEntity? Category);

[OrmEntity]
internal sealed partial class EditorEntity
{
    public int Id { get; set; }

    public List<CategoryEntity>? Published { get; set; }

    public IReadOnlyList<CategoryEntity>? Drafts { get; set; }
}

[OrmEntity]
internal sealed partial record RevisionEntity(int Id, CategoryEntity? Original, CategoryEntity? Current);

[OrmEntity]
internal sealed partial record SimpleEntity(int Id);
