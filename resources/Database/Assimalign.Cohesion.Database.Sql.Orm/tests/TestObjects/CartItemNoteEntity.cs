using System;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

[OrmEntity]
internal sealed partial class CartItemNoteEntity
{
    public Guid Id { get; set; }

    public CartItemEntity? Item { get; set; }
}
