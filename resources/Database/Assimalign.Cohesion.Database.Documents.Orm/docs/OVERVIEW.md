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

### Several classes in one collection

One collection can hold documents of several classes. Each class then names the value that tells its documents apart.
These two have no base class in common:

```csharp
DocumentModelBuilder model = new();

model.Collection<OrderEntity>("shop", order => order.HasDiscriminator("type", "order"));
model.Collection<CustomerEntity>("shop", customer =>
{
    customer.HasDiscriminator("type", "customer");
    customer.HasMany(c => c.Orders).WithOne(o => o.Customer);
});

IOrmModel built = model.Build();
```

```
shop { checkedAt, id, total, type = order, customerId } key (id)
shop { id, name, type = customer } key (id)
```

The classes share the keys of the collection, so an order and a customer in `shop` need different ones. When the class
has a property of this name, such as a `Type`, the property holds the value.

A class that derives from another entity is stored with it when it has no name of its own. It has the key, the names
and the relationships of its base, so a list of notifications can hold e-mails and text messages. The base is abstract
here, and one that is not needs a value as well:

```csharp
[OrmEntity]
public abstract partial class NotificationEntity
{
    public Guid Id { get; set; }

    public string? Message { get; set; }
}

[OrmEntity]
public sealed partial class EmailNotificationEntity : NotificationEntity
{
    public string? Address { get; set; }
}

[OrmEntity]
public sealed partial class TextNotificationEntity : NotificationEntity
{
    public string? Phone { get; set; }
}
```

```csharp
model.Collection<NotificationEntity>("notifications");
model.Collection<EmailNotificationEntity>(email => email.HasDiscriminator("kind", "email"));
model.Collection<TextNotificationEntity>(text => text.HasDiscriminator("kind", "text"));
```

```
notifications { id, message } key (id)
notifications { id, message, address, kind = email } key (id)
notifications { id, message, phone, kind = text } key (id)
```

## Dependencies

- `Assimalign.Cohesion.Orm`, the base.
- `Assimalign.Cohesion.Database.Documents.Client`, which will run the queries. Nothing calls it yet.

See [DESIGN.md](./DESIGN.md) for the conventions and when to nest instead of refer.
