# Assimalign.Cohesion.Database.KeyValuePair.Orm: design

## Design intent

A Key-Value database finds entries by key and by key prefix, and by nothing else. A relationship is only
useful there when it is part of the key, so that is what the builder makes of one.

## Where it sits

This package references the base and the client of its database. An arrow means "references".

```mermaid
flowchart LR
    KeyValueOrm["Database.KeyValuePair.Orm (this package)"] --> Root["Orm (base)"]
    KeyValueOrm --> KeyValueClient["Database.KeyValuePair.Client"]
```

## Conventions

| What | Default name | Example | Replaced with |
| --- | --- | --- | --- |
| Entry without a parent | The class without its `Entity` suffix in kebab case, as a regular plural | `UserNotificationEntity` has the key `user-notifications/{id}` | `Entry<T>(name, ...)` |
| Entry under a parent | The property that leads to it, in kebab case | `Items` puts an item at `carts/{id}/items/{sku}` | `Entry<T>(name, ...)`, or `HasSegment(segment)`, or `HasSegment<T>(segment)` in a one-to-one relationship |
| Property in the value | Camel case, with a value object's path joined | `Info.GivenName` maps to `infoGivenName` | `Member(...).HasName(name)` |

For an entry under a parent, the segment comes from the first of these that exists: `HasSegment`, the name
given to `Entry`, the property on the parent, the default name of the entry.

The plural follows the regular rules of English, and a name that ends in a single `s` is taken for one already.
`Person` becomes `persons` and `Status` stays `status`, so a class like these needs a name.

## Decisions

### The parent is part of the key

The entry of a cart item sits under its cart, at `carts/{id}/items/{sku}`. Its key in the neutral model is
therefore the reference `Cart` and then the `Sku`, although the application declares only the `Sku`. `FindAsync` takes
both, and two carts can hold the same `Sku`.

- **The parent alone is a key only when `HasKey` names it.** `profile.HasKey(p => p.User)` is one profile for each
  user, at `users/{id}/profile`. Without that line a class with no key of its own is refused, because a forgotten
  key would otherwise leave one entry for each parent.
- **A property that repeats the key of the parent is not the parent.** An item with a `CartId` beside its `Cart` names
  the `Cart` in `HasKey`, or neither. The `CartId` is refused there, because the key would have that value twice. The
  other databases take `HasKey(i => i.CartId, i => i.Sku)`, so a class that is mapped to one of them as well needs its
  own line here. The builder knows such a property by [the names that SQL looks
  for](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#a-stored-property-can-be-the-foreign-key).
- **In a one-to-one relationship** the child is the entity that
  [holds the reference](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#one-side-holds-the-reference).
  `HasSegment<ProfileEntity>("profile")` names the segment and the child.

### A key has one parent

An entry sits in one place. A many-to-many relationship and a second parent would both need the entry in
two places, or a second entry that has to be kept equal to the first. The builder refuses them, because
an application should choose that cost and not find out about it.

### An entry cannot contain itself

A folder that contains folders has a key of unknown length, so there is no template for it. The builder
follows the parents of every entry and refuses a circle.

### Several classes can share a prefix

Entries of several classes can sit under one prefix, such as `notifications/{id}`. They need [a
discriminator](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#several-classes-in-one-place-need-a-discriminator), which
is a property in the value. A class that derives from another entity has the parent of that one, because the parent is
part of the key.

What stands in braces does not count, so `carts/{id}/items` and `carts/{code}/items` are one prefix. Prefixes are
compared, and not keys: `files/{bucket}/{path}` and `files/{id}/settings` are two places, although a path `settings`
gives the same key in both. Such a model needs a segment that no key can have.

### There are sets, and no queries

Without a query language, a `Where` on anything but the key would read every entry. This database will have an
`IOrmEntitySet<T>` and no `IOrmQuerySet<T>`. Reading an entity with everything under it is a scan of its key, and
that gets a method of its own.

## What the builder refuses

- A many-to-many relationship.
- An entry with two parents.
- An entry under its own key, directly or through others.
- A key that repeats the key of the parent.
- `HasSegment` without a class in a one-to-one relationship between two classes, and with a class that cannot be under
  the other one.
- Classes under one prefix that do not tell their entries apart.
- A parent of a derived class that its base does not have.
- Two values of one entry with the same property name. Case counts.

## What the engine asks of the sets

The contracts of the base were tried on the real engine with code that was thrown away (2026-12-22). All but one
promise could be kept:

- **Several entities cannot be saved together.** The engine has no command that writes more than one key, so
  `SaveChangesAsync` cannot promise "together or not at all". It can do so inside its own process already, and
  one new command that writes several keys, each on its condition, would be enough.
- **An entry may have 8,070 bytes**, its key included, and a zero byte counts twice. A larger entity cannot be
  stored.
- **The engine sees bytes and no classes** (2026-12-23). It replaces and removes an entry of another class without an
  error, also with the right tag. An update and a removal have to read the entry first and look at the
  discriminator. A `LIMIT` counts the entries of all classes, so a page can come back with none of the right one.

## Not here yet

- A reference that is stored in the value. This is what an entity with a second relationship needs, and
  until then it cannot be mapped.
- Everything in the ["Not here yet" list of the base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).
