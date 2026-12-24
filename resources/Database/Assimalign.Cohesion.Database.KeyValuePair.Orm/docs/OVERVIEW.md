# Assimalign.Cohesion.Database.KeyValuePair.Orm

## Summary

Maps entity classes to the entries of a Cohesion Key-Value database. `KeyValueModelBuilder` maps an
entity to an entry and puts related entities under the key of their parent, so that a scan of one key
prefix reads an entity with everything under it.

## Usage

```csharp
[OrmEntity]
public sealed partial class CartEntity
{
    public Guid Id { get; set; }

    public List<CartItemEntity>? Items { get; set; }
}

[OrmEntity]
public sealed partial class CartItemEntity
{
    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }

    public CartEntity? Cart { get; set; }
}
```

```csharp
KeyValueModelBuilder model = new();

model.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
model.Entry<CartItemEntity>(item => item.HasKey(i => i.Sku));

IOrmModel built = model.Build();
```

`built.ToString()` writes the key and the value of each entry:

```
carts/{id} = { id }
carts/{id}/items/{sku} = { sku, quantity }
```

`HasKey` names what is the item's own. The cart is part of the key as well, because the item sits under it, so an item
is found by both: `FindAsync([cartId, sku])`.

## Dependencies

- `Assimalign.Cohesion.Orm`, the base.
- `Assimalign.Cohesion.Database.KeyValuePair.Client`, which will run the queries. Nothing calls it yet.

See [DESIGN.md](./DESIGN.md) for the conventions and what the builder refuses.
