using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests;

[OrmEntity]
internal sealed partial class CartEntity
{
    public Guid Id { get; set; }

    public List<CartItemEntity>? Items { get; set; }
}

[OrmEntity]
internal sealed partial class CartItemEntity
{
    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }

    public CartEntity? Cart { get; set; }
}
