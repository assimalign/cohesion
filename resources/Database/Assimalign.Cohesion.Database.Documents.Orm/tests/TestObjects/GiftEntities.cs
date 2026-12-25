using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

// The whole key of a gift is the one of its item, which has two parts.
[OrmEntity]
internal sealed partial record ItemGiftEntity(CartItemEntity? Item, string Message);

[OrmEntity]
internal sealed partial class GiftCardEntity
{
    public int Id { get; set; }

    public ItemGiftEntity? Gift { get; set; }
}

[OrmEntity]
internal sealed partial class WishListEntity
{
    public int Id { get; set; }

    public List<string>? ItemIds { get; set; }

    public List<CartItemEntity>? Items { get; set; }
}
