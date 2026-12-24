using System;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Orm.Sql.Tests;

[OrmEntity]
internal sealed partial class CartItemNoteEntity
{
    public Guid Id { get; set; }

    public CartItemEntity? Item { get; set; }
}
