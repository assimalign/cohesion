using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

// A project has one budget, and boards with cards. A board repeats the key of its project, and a card has a key of two parts and
// does not know its board.
[OrmEntity]
internal sealed partial class ProjectEntity
{
    public string Code { get; set; } = string.Empty;

    public string? Title { get; set; }

    public BudgetEntity? Budget { get; set; }

    public List<BoardEntity>? Boards { get; set; }
}

[OrmEntity]
internal sealed partial class BudgetEntity
{
    public decimal Amount { get; set; }

    public ProjectEntity? Project { get; set; }
}

[OrmEntity]
internal sealed partial class BoardEntity
{
    public string? ProjectCode { get; set; }

    public int Number { get; set; }

    public string? Name { get; set; }

    public ProjectEntity? Project { get; set; }

    public List<CardEntity>? Cards { get; set; }
}

[OrmEntity]
internal sealed partial class CardEntity
{
    public DateOnly Day { get; set; }

    public int Position { get; set; }

    public string Text { get; set; } = string.Empty;

    public List<CommentEntity>? Comments { get; set; }
}

[OrmEntity]
internal sealed partial class CommentEntity
{
    public int Id { get; set; }

    public string? Text { get; set; }
}

// Any property of a sample can be its key.
[OrmEntity]
internal sealed partial record AlbumEntity(int Id, List<SampleEntity>? Samples);

// The key of a category is a number.
[OrmEntity]
internal sealed partial record LinkEntity(int Id, string? CategoryId, CategoryEntity? Category);

[OrmEntity]
internal sealed partial record BookmarkEntity(int Id, Uri? Address);
