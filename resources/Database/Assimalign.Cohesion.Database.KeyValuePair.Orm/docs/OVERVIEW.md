# Assimalign.Cohesion.Database.KeyValuePair.Orm

## Summary

Reads and saves the entities of an application in a Cohesion Key-Value database. The application derives a context from
`KeyValueOrmContext`. The context declares the key of each entity. What belongs to an entity is stored under its key, so
one request reads a cart with all of its items.

The database finds entries by their keys and in no other way. So the sets of this package have no `Where`.

## A context

```csharp
[OrmEntity]
public sealed partial class CartEntity
{
    public Guid Id { get; set; }

    public string? Voucher { get; set; }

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
public sealed class ShopContext : KeyValueOrmContext
{
    public ShopContext(KeyValueClient client)
        : base(client)
    {
    }

    public KeyValueOrmEntitySet<CartEntity> Carts => Set<CartEntity>();

    public KeyValueOrmEntitySet<CartItemEntity> Items => Set<CartItemEntity>();

    protected override void ConfigureModel(KeyValueModelBuilder model)
    {
        model.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
        model.Entry<CartItemEntity>(item => item.HasKey(i => i.Sku));
    }
}
```

An application has one `KeyValueClient`, which keeps the open connections. It creates a context for each unit of work,
such as a request:

```csharp
await using ShopContext db = new(client);
```

`db.Model.ToString()` writes the key and the value of each entry:

```
carts/{id} = { id, voucher }
carts/{id}/items/{sku} = { sku, quantity }
```

`HasKey` names what is the item's own. The cart is part of the key as well, because the item is stored under it. So two
carts can have an item with the same `Sku`.

A cart with one item is stored like this:

```
carts/3f0c5a52-2f0c-4b39-8f4a-6d1f2f5f9a01             {"id":"3f0c5a52-2f0c-4b39-8f4a-6d1f2f5f9a01"}
carts/3f0c5a52-2f0c-4b39-8f4a-6d1f2f5f9a01/items/PEN   {"sku":"PEN","quantity":3}
```

The value of an entry is a JSON object. Dates, enums and lists are written [as in a
document](../../Assimalign.Cohesion.Database.Documents.Orm/docs/OVERVIEW.md#how-values-are-stored). A value object is
not an object of its own there. Its properties have joined names, such as `infoGivenName`.

**An entry can have 8,070 bytes**, its key included. A long text or a picture needs another place, such as a Blob
database.

### The model

`db.Model` is a `KeyValueOrmModel`. The entry of each entity says how its key is written and what is in it. The context
works with the same objects, and an application can read them too:

```csharp
KeyValueOrmEntity item = db.Model.Entities.Single(entity => entity.Type == typeof(CartItemEntity));

string pattern = item.Entry.KeyPattern; // carts/{id}/items/{sku}
string[] names = [.. item.Entry.Properties.Select(property => property.Name)]; // sku, quantity
```

| Class | [Layer](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#one-neutral-model-and-a-model-of-its-own-for-each-database) | What it adds to the [neutral model](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#the-neutral-model) |
| --- | --- | --- |
| `KeyValueOrmEntity` | Application | The `Entry` that stores the entity |
| `KeyValueOrmNavigation` | Application | Nothing, because the key of the parent is the start of the other key |
| `KeyValueOrmEntry` | Data | `KeyPattern`, and the `Properties` of the JSON object |
| `KeyValueOrmProperty` | Data | `Name`, the `Member` of the entity, and the `Navigation` when it repeats the key of the parent |

## Finding

```csharp
CartItemEntity? pen = await db.Items.FindAsync([cartId, "PEN"]);

CartEntity? cart = await db.Carts.FindWithChildrenAsync([cartId]);
```

- **`FindAsync` reads one entry.** The key of the parent comes first, and then the item's own. A parent whose key has
  several parts takes its own `object[]`, as in `FindAsync([new object[] { day, number }, "PEN"])`.
- **`FindWithChildrenAsync` reads an entity with everything under it**, at every depth and with one request. The lists
  are complete then, and in the order of their keys.

What has to be found in another way needs an entry of its own. To find a customer by e-mail address, store another
entity with the address as its key and the id of the customer as its value. A save stores both together.

## Saving

```csharp
CartEntity cart = (await db.Carts.FindWithChildrenAsync([cartId]))!;
cart.Voucher = "WELCOME";
cart.Items!.RemoveAll(i => i.Sku == "PEN");
cart.Items.Add(new CartItemEntity { Sku = "MUG", Quantity = 1 });

int saved = await db.SaveChangesAsync();
```

[Everything about saving in SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#saving) that does not need
a foreign key holds here as well. The save finds what changed, and stores everything together or not at all. This is
different:

- **Properties that the class does not have stay in the entry.** Two applications can keep different things about a
  cart.
- **A new entity needs its parent**, in the database or in the same save. `ReferenceNotFound` says that it is missing.
- **An entity with others under it cannot be removed alone.** The others would stay without it, so the save fails with
  `StillReferenced`. Remove them together:

```csharp
CartEntity old = (await db.Carts.FindWithChildrenAsync([cartId]))!;
old.Items!.ForEach(db.Items.Remove);
db.Carts.Remove(old);
```

A save that fails throws an `OrmException` with [the same codes as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#when-a-save-fails). A lookup that fails throws the
`KeyValueClientException` of the client.

## Coming from Entity Framework

What the [table for SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#coming-from-entity-framework) says
about contexts, keys and saving holds here as well. There are no queries: `FindWithChildrenAsync` takes the place of
`Include`, and nothing takes the place of `Where`, `OrderBy` and `Select`.

## Dependencies

- `Assimalign.Cohesion.Orm`, the base.
- `Assimalign.Cohesion.Database.KeyValuePair.Client`, which sends the requests and keeps the connections.

See [DESIGN.md](./DESIGN.md) for the conventions, what the builder refuses, how a save works, and what is not here yet.
