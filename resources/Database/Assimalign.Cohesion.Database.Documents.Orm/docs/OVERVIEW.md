# Assimalign.Cohesion.Database.Documents.Orm

## Summary

Maps entity classes to the collections of a Cohesion Documents database. `DocumentModelBuilder` maps an
entity to a collection, a value object to a nested object, and a relationship to a field that holds the
key of the related document.

## Usage

With the entities from the [overview of the base package](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md):

```csharp
DocumentModelBuilder model = new();

model.Collection<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
model.Collection<UserNotificationEntity>();

IOrmModel built = model.Build();
```

`built.ToString()` writes one line for each collection, with the path of every field:

```
users { id, info.givenName, info.surname } key (id)
userNotifications { id, message, userId } key (id)
```

A stored user is `{ "id": ..., "info": { "givenName": ..., "surname": ... } }`.

One collection can hold documents of several classes, each with a value that says which class it is. The
[overview of the base package](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md#several-classes-in-one-place) has an
example.

## Dependencies

- `Assimalign.Cohesion.Orm`, the base.
- `Assimalign.Cohesion.Database.Documents.Client`, which will run the queries. Nothing calls it yet.

See [DESIGN.md](./DESIGN.md) for the conventions and when to nest instead of refer.
