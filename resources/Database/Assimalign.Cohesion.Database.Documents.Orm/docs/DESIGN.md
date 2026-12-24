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

### Several classes in one collection need a discriminator

When documents of several classes are in one collection, each class names the value that tells its documents apart, as in
`order.HasDiscriminator("type", "order")` (decided 2026-12-23). No other database package has this verb (decided
2026-12-24), so [every class has a place of its
own](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#every-class-has-a-place-of-its-own) there.

- **Each class has its own value on itself.** Entity Framework lists the values on the base class. Classes in one
  collection often have no base class in common.
- **The value has no default.** The database exists already. A value that is guessed from the name of the class would
  match nothing in it, and every query would come back empty without an error.
- **A forgotten one is refused.** Without it a query for orders would return customers as well.
- **A derived class is stored with its base**, unless it has a name of its own. It has the collection, the key, the
  names and the relationships of its base and declares only what it adds, so the base is declared first. A list of
  notifications can then hold e-mails and text messages. `BaseType` says so in the neutral model.
- **A derived class with a name of its own is an entity of its own.** A query for its base does not find it.
- **A property can hold the value.** The name can be that of a property or the one that was given to it with
  `HasName`, as for `HasField`, and the property keeps its stored name. Without such a property the value is a field
  beside the others with exactly this name. What is stored comes from the class of the object and never from the
  property, because a new object has not set it yet.
- **A key is unique in its collection**, and not in its class. An order 1 and a customer 1 cannot be in one collection.
  Where each class has numbers of its own, a property that holds the discriminator can be a part of the key, as in
  `HasKey(o => o.Type, o => o.Id)`.

## What the builder refuses

- Two values of one collection with the same field name, and a key with one field twice. Case counts.
- Two relationships of one entity that would use the same field. The message asks for `HasField`.
- A stored value in the field of a reference that cannot hold the key: it has another type, it is a list of another
  type, it is inside a value object, or it is itself the key that the reference leads to. A property that is named after
  the relationship is refused for its type also when `HasName` gave it another field.
- `HasField` without a class in a one-to-one relationship between two classes, and with a class that cannot have the
  field.
- A field that is also an object, such as `HasField("info")` beside a value object `Info`.
- Classes in one collection that do not tell their documents apart: one without a discriminator, two with the same value,
  or values with different names or types.
- A discriminator that is the whole key, that has another type than its property, or whose property only a derived class
  has. One without a property in the field of another value or of a reference. A property can be the reference as well, and
  then the two have one value.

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

- The discriminator in every statement, and not only in a query. A find, a change, a removal and a reference that leave
  it out can meet a document of another class with the same key. A query asks for the values that the model knows, so a
  document with none or an unknown one is not returned.
- A key of several values that the class keeps itself. The reference is always one field, `pupilId`. A `PupilSchool` and
  a `PupilNumber` beside `Pupil` are stored next to it, so the document holds the key twice. A value object `PupilId` is
  refused, because it would be the same field, unless `HasField` gives the reference another name. Leave them out of the
  class until then.
- Everything in the ["Not here yet" list of the base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).
