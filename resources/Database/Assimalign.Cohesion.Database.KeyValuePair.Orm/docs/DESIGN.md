# Assimalign.Cohesion.Database.KeyValuePair.Orm: design

## Design intent

A Key-Value database finds entries by key and by key prefix, and by nothing else. A relationship is only
useful there when it is part of the key, so that is what the builder makes of one. An entity and everything under it are
then one range of keys, and the context reads that range with one request.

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

### A prefix holds one class

Two classes under one prefix are refused, because nothing would tell their entries apart. A class that derives from
another entity has a prefix of its own.

What stands in braces does not count, so `carts/{id}/items` and `carts/{code}/items` are one prefix. Prefixes are
compared, and not keys: `files/{bucket}/{path}` and `files/{id}/settings` are two places, although a path `settings`
gives the same key in both. Such a model needs a segment that no key can have.

### There are sets, and no queries

Without a query language, a `Where` on anything but the key would read every entry. So the set of this package is only
an `IOrmEntitySet<T>`, and [LINQ does not work on
it](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#what-a-set-can-do-is-in-its-interfaces) (decided
2026-12-29). `KeyValueOrmEntitySet<T>` has one method more, `FindWithChildrenAsync`.

- **Why it is not an `Include`.** A scan returns everything under a key. To leave out one of the lists would take a
  request for each of the others, and these would see different states of the database.
- **Why `FindAsync` does not do it.** Everything under a user can be very much, and the caller has to say that it is
  wanted.

## What the builder refuses

- A many-to-many relationship.
- An entry with two parents.
- An entry under its own key, directly or through others.
- A key that repeats the key of the parent.
- `HasSegment` without a class in a one-to-one relationship between two classes, and with a class that cannot be under
  the other one.
- Two classes under one prefix.
- Two values of one entry with the same property name. Case counts.

## The context

`KeyValueOrmContext` has the members of `SqlOrmContext`, and for the same reasons: it is [an abstract
class](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#an-abstract-class-as-in-entity-framework), it needs [no
factory and no pool](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#no-factory-and-no-pool-of-contexts)
because `KeyValueClient` keeps the connections, and it [remembers what it
loaded](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#the-context-remembers-what-it-loaded). Most of the
code behind it is [source that the packages
share](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#what-the-contexts-share-is-mostly-source).

### How keys and values are written

- **A part of a key is its value as a text**, such as `2026-03-04`, `2.5` or `true`. A `/` in it is written as `~1` and
  a `~` as `~0`, as in a JSON Pointer (RFC 6901), so a slash always separates two parts.
- **A key that this class would write in another way is refused**, such as `carts/07` for the number 7. Two entries
  would be one entity otherwise.
- **The value has all values of the entity**, also the parts of its own key, so that nobody has to take a key apart to
  read them. When the two differ, the key counts. The key of the parent is only there when a property such as `CartId`
  repeats it.
- **A property without a value is left out**, and one that the class does not have stays in the entry.

### Reading

`FindAsync` is one `GET`. `FindWithChildrenAsync` is one `SCAN`, from the key itself up to the key with a `0` behind it.
That is the character after the slash, so everything under the key is in this range.

- **One request sees one state of the database.** A `GET` for the entity and a `SCAN` for the rest could see two.
- **The range can have other entries in it.** For the products `PEN` and `PEN-BLUE`, a scan of the first one returns the
  second one with everything under it. The context drops them. A GUID or a whole number as the key has no such
  neighbors.
- **A list is sorted by the values of the keys.** The database sorts them as texts, where `10` comes before `9`.
- **An entry that is not in the model is skipped**, so other programs can keep their own under the same key.

## Saving

A save finds, orders and repeats its changes [as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#saving). It writes the entries in another way.

### All entries are one command

```
WRITE PUT @k0 @v0 IF ABSENT PUT @k1 @v1 IF @e1 DELETE @k2 IF @e2
```

The database checks every condition before it changes anything, and then writes all entries or none. This [command of
the engine](../../Assimalign.Cohesion.Database.KeyValuePair/docs/DESIGN.md#typed-execution-and-the-wire-command-grammar)
was added for the context. With one key for each command, a save that fails halfway would leave the first entries
stored.

- **An entry is written as a whole**, and only when it still is the one that the context saw last. The `ETag` of the
  entry says that.
- **When somebody else changed it, the save reads it again**, puts in only what this save changes, and sends everything
  once more, up to ten times. So two programs can change different properties of a cart at the same time, and both
  changes stay.
- **With a version, the save stops there.** When the entry that it read again has [another
  number](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#a-version-is-a-number-that-the-save-writes),
  the error is `Outdated`. The `ETag` still makes sure that nobody changes the entry after this comparison.
- **An entity that takes the place of a removed one is one write.** Nothing of the old entry stays, and what is stored
  under the key belongs to the new entity.

### The context looks after the parents

The database does not know that one entry belongs to another. So a save asks before it writes:

- **Whether the parent of a new entity exists**, with an `EXISTS`, unless the context has loaded it or stores it as
  well.
- **Whether something is left under a removed entity**, with a `SCAN`, unless its class cannot have anything under it.
  Entries that are not in the model do not count, and stay where they are.
- **What the entry has**, with a `GET`, when an updated or removed entity was never loaded.

**Another program can still come in between.** When it removes a cart while this save adds an item to it, the item stays
without a cart, and only its own key leads to it.

### Which error says what

| What happened | `Code` |
| --- | --- |
| The key of a new entity has an entry | `AlreadyExists` |
| A changed or removed entity has none any more | `NotFound` |
| The entity has a version, and its entry has another one by now | `Outdated` |
| Something is stored under a removed entity, and the save does not remove it | `StillReferenced` |
| The parent of a new entity is neither stored nor in the save | `ReferenceNotFound` |
| Somebody else changed an entry at every attempt, or another transaction did (`CV04101`, `CK04015`) | `Conflict` |
| The database refuses the connection or the request, or cannot be reached | `Unavailable` |
| The connection broke while the save waited for the answer, or the commit was not confirmed (`CV06102`) | `OutcomeUnknown` |
| Anything else, such as an entry that is too large (`CV06105`) | `Unknown` |

A missing required value is `ValueMissing`, and it is found before anything is sent.

## What it costs

Measured on 2026-12-25 with NativeAOT and the engine in the same process, so without a network. Each number is a median.

| Work | With the client | With a context |
| --- | --- | --- |
| Find an entry by its key | 0.02 ms | 0.03 ms |
| One customer with 3 carts and their 6 items | 0.05 ms with a scan | 0.17 ms |
| Insert an entry | 0.03 ms | 0.1 ms |
| Find an entry, change a property and save | 0.06 ms | 0.2 ms |
| Insert 1,000 entries | 8 ms in one command | 12 ms |
| One cart with 1,000 items | 3 ms with a scan | 6.3 ms |
| One cart with 10,000 items | 32 ms with a scan | 91 ms |

- **An entry can have 8,070 bytes**, its key included, and a key 1,024. The database adds 22 bytes of its own, so its
  error speaks of 8,092. The error of the save names the class of the entity.
- **A save can have 16 MiB**, because it is one command. 50,000 small items of one cart took 2.2 s, and 100,000 did not
  fit. The context does not split such a save, because its parts would not be stored together.
- **`FindWithChildrenAsync` reads everything**, however much it is. The 50,000 items took 0.9 s, and the context kept
  140 MB for them.
- **A save compares about 1,000 entities in a millisecond.** With 10,000 loaded entities a single change takes 11 ms, so
  a long job should create a new context now and then.

## AOT posture

As [in SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#aot-posture), nothing looks a member up at run
time, and no code is generated then. There are no lambdas to translate either.

[`Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample`](../samples/Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample/Program.cs)
saves, finds and changes the customers of a small shop on the engine. `.github/workflows/resource-database.yml`
publishes it with NativeAOT, where every trim or AOT warning is an error, and runs it.

## Not here yet

- **A list of all entities of a class**, such as all carts. A scan of `carts/` would return their items as well.
- **A reference that is stored in the value.** This is what an entity with a second relationship needs, and
  until then it cannot be mapped.
- **A condition on an entry that the save does not write**, so that a parent cannot disappear in between.
- What a context for SQL [cannot do either](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#not-here-yet) and
  is not about queries: keys that the database generates, and a transaction around several saves.
- Everything in the ["Not here yet" list of the
  base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).
