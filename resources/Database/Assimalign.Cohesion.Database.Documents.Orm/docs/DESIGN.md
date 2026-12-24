# Assimalign.Cohesion.Database.Documents.Orm: design

## Design intent

Map entities to documents that refer to each other by key, and keep what belongs inside a document
inside it.

## Where it sits

This package references the base and the client of its database. An arrow means "references".

```mermaid
flowchart LR
    DocumentsOrm["Database.Documents.Orm (this package)"] --> Root["Orm (base)"]
    DocumentsOrm --> DocumentsClient["Database.Documents.Client"]
```

## Conventions

| What | Default name | Example | Replaced with |
| --- | --- | --- | --- |
| Collection | The class without its `Entity` suffix in camel case, as a regular plural | `UserNotificationEntity` maps to `userNotifications` | `Collection<T>(name, ...)` |
| Field | Camel case, with a value object as a nested object | `Info.GivenName` maps to `info.givenName` | `Member(...).HasName(path)` |
| Reference | The reference in camel case, with `Id` | `User` maps to `userId` | `HasField(field)`, or `HasField<T>(field)` in a one-to-one relationship |
| Many-to-many | The property that declares it, in camel case | `Tags` maps to `tags` | `HasField(field)` |

`HasName` takes the whole path, so `HasName("info.first")` names a field inside `info`.

The plural follows the regular rules of English, and a name that ends in a single `s` is taken for one already.
`Person` becomes `persons` and `Status` stays `status`, so a class like these needs a name.

## Decisions

### A relationship refers, and a value object nests

A relationship is always a field with the key of another document. Data that belongs to one document,
and is read and written with it, is a value object or a list of value objects. The class says which of the
two it is, so the builder has no verb to embed a related entity.

### One side holds a many-to-many relationship

The document of the entity that declares the relationship holds an array of keys. Writing the keys on
both sides would need two writes to stay equal. The cost is that reading from the other side searches
the array, so declare the relationship on the entity it is usually read from.

### A stored property can be the reference

An entity may keep the key of a related entity as a property of its own, such as `UserId` beside `User`. It is found
by its name and its type, [as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#a-stored-property-can-be-the-foreign-key), and the document
holds its field once, whatever `HasName` calls it. `HasField` with the name or the field of another stored property
makes that one the reference. In a one-to-one relationship it takes the class whose document has the field.

The keys of a many-to-many relationship are never found by name. `HasField` names the stored list that has them. It
needs elements of the type of the key, or of the type that key is stored as.

## What the builder refuses

- Two values of one collection with the same field name, and a key with one field twice. Case counts.
- Two relationships of one entity that would use the same field. The message asks for `HasField`.
- A stored value in the field of a reference that cannot hold the key: it has another type, it is a list of another
  type, it is inside a value object, or it is itself the key that the reference leads to. A property that is named after
  the relationship is refused for its type also when `HasName` gave it another field.
- `HasField` without a class in a one-to-one relationship between two classes, and with a class that cannot have the
  field.
- A field that is also an object, such as `HasField("info")` beside a value object `Info`.
- A discriminator of its own in the field of a reference. A property can be both, and then the two have one value.
- Classes in one collection that do not tell their documents apart. They need [a
  discriminator](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#several-classes-in-one-place-need-a-discriminator).

Every relationship can be a field, so nothing else is refused beyond the checks of the base. Classes in one collection
can have a field of the same name with different types, because a document has no fixed columns.

## What the engine asks of the queries

The contracts of the base were tried on the real engine with code that was thrown away (2026-12-22). Everything
worked. The next step has to know this:

- **A save is one statement for each collection**, between `BEGIN` and `COMMIT`.
- **The engine has no foreign keys.** It stores a reference to a document that does not exist, and removes a document
  that others still refer to. Whether the ORM should check that is open.
- **Reading the related documents of a list takes a subquery**, because a join follows a reference only from the
  document that holds it.
- **A date has to be stored as text of a fixed width.** With a varying number of digits the order of the text is
  not the order of the dates.

A collection with several classes was tried in the same way (2026-12-23):

- **`MERGE` takes no condition besides the key**, so it changes a document of any class. The discriminator goes into
  both `WHEN MATCHED` clauses: `OR t.type IS DISTINCT FROM s.t` makes a document of another class fail with `CD01046`.
- **`JOIN` takes none either.** In the `WHERE` the discriminator would drop the document that refers. It works in the
  projection: `CASE WHEN o.type = @type THEN ... ELSE NULL END`.
- **`GetAsync` returns a document of any class**, so a `FindAsync` looks at the field.
- **`IN` on the discriminator alone reads the whole collection**, and `=` uses an index.
- **The engine compares no `Guid` and no enum.** The value is sent as the text or the number that is stored.

## Not here yet

- A key of several values that the class keeps itself. The reference is always one field, `pupilId`. A `PupilSchool` and
  a `PupilNumber` beside `Pupil` are stored next to it, so the document holds the key twice. A value object `PupilId` is
  refused, because it would be the same field, unless `HasField` gives the reference another name. Leave them out of the
  class until then.
- Everything in the ["Not here yet" list of the base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).
