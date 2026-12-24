# Assimalign.Cohesion.SourceGeneration.Orm Overview

The ORM generator runs while a project compiles. It describes each class marked `[OrmEntity]`: which values the class
stores, and which of its properties are relationships. It also writes how an entity is created from its stored values
and how it is read. The model builders of
[`Assimalign.Cohesion.Orm`](../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md) and the contexts of the
databases use what it wrote, so nothing looks at the class with reflection while the application runs. Where the mark
names a model, the generator writes the class as well.

## An entity that is written by hand

For this entity:

```csharp
namespace Shop.Data;

public readonly record struct UserId(Guid Value);

public sealed record UserInfo(string? GivenName, string? Surname);

[OrmEntity]
public sealed partial class UserEntity
{
    public UserId Id { get; set; }

    public UserInfo? Info { get; set; }

    public List<UserNotificationEntity>? Notifications { get; set; }
}
```

it writes `Shop.Data.UserEntity.g.cs`, shown here without its first lines and the `global::` qualifiers:

```csharp
partial class UserEntity : IOrmEntity<UserEntity>
{
    static IReadOnlyList<OrmEntityMember> IOrmEntity<UserEntity>.Members =>
    [
        new("Id", typeof(UserId), typeof(Guid), true)
        {
            StoredPath = "Value",
            ToStored = static value => ((UserId)value).Value,
            FromStored = static value => new UserId() { Value = (Guid)value! },
        },
        new("Info", typeof(UserInfo), null, false)
        {
            FromStored = static value =>
            {
                var values = (object?[])value!;
                return values[0] is null && values[1] is null ? default(UserInfo) : new UserInfo(GivenName: (string)values[0]!, Surname: (string)values[1]!);
            },
        },
        new("Info.GivenName", typeof(string), typeof(string), false),
        new("Info.Surname", typeof(string), typeof(string), false),
    ];

    static IReadOnlyList<string> IOrmEntity<UserEntity>.Navigations =>
    [
        "Notifications",
    ];

    static UserEntity IOrmEntity<UserEntity>.Create(ReadOnlySpan<object?> values) => new UserEntity()
    {
        Id = new UserId() { Value = (Guid)values[0]! },
        Info = values[1] is null && values[2] is null ? default(UserInfo) : new UserInfo(GivenName: (string)values[1]!, Surname: (string)values[2]!),
        Notifications = null!,
    };

    static void IOrmEntity<UserEntity>.GetValues(UserEntity entity, Span<object?> values)
    {
        values[0] = entity.Id.Value;
        values[1] = entity.Info?.GivenName;
        values[2] = entity.Info?.Surname;
    }

    // HasValue, SetValue, GetNavigation and SetNavigation follow.
}
```

A row of `Members` has the path of a value, its type, the type it is stored as, and whether it is required. A
row without a stored type is a value object, and the rows of its members follow it. Where a value is stored as another
type, the row also has the conversions.

The methods work on one entity. The stored values are always all of them, in the order of the rows with a stored type:

| Method | Does |
| --- | --- |
| `Create` | Creates an entity from its stored values, without its relationships |
| `GetValues` | Reads the stored values of an entity |
| `HasValue` | Is `false` for a value that the model of a converted entity does not have, until somebody sets it |
| `SetValue` | Replaces the value of one property |
| `GetNavigation`, `SetNavigation` | Read and replace a relationship, by its place in `Navigations` |

## An entity that is written from a model

A mark can name a model. These two are for the `Customer` and the `Order` in the [overview of
`Assimalign.Cohesion.Orm`](../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md#written-from-a-model):

```csharp
[assembly: OrmEntity(typeof(Customer))]
[assembly: OrmEntity(typeof(Order))]
```

`Shop.Database.CustomerEntity.g.cs` then holds the whole class. It starts like this:

```csharp
[OrmEntity(typeof(Customer))]
public sealed partial class CustomerEntity : IOrmEntity<CustomerEntity>, IOrmImplicitModelOperators<Customer, CustomerEntity>
{
    public Guid Id { get; set; }
    public string? Name { get; set; }
    public List<OrderEntity>? Orders { get; set; }

    [return: NotNullIfNotNull(nameof(entity))]
    public static implicit operator Customer?(CustomerEntity? entity)
    {
        if (entity is null)
        {
            return null;
        }

        return new Customer()
        {
            Id = entity.Id,
            Name = entity.Name,
            Orders = entity.Orders is null ? null : [.. entity.Orders],
        };
    }
```

The cast from the model and the description follow. The class gets its members from the models that are listed:

| In the models | In the entity |
| --- | --- |
| A value that the cast to the model can set | The same property, with `get; set;` |
| A property whose type is a listed model, or a list of one | A property of the type `OrderEntity?` or `List<OrderEntity>?` |
| The only list of another model that leads to this one, as `Customer.Orders` leads to an `Order` | A property that leads back and is named after that model: `CustomerEntity? Customer` |
| A listed model as the base class | The entity of that model as the base class |

The class is called after the model, with `Entity` behind it. A `partial` class of that name in the application adds to
it, in whatever namespace it is, and what that class declares is not written again. Without one, the entity is in the
root namespace of the project. A mark that names the model gives a class any other name.

The initial values of a model and its `required` are not taken over. A public field of a model is not read, and nothing
warns about it.

## Diagnostics

A class that cannot be stored is a build error, and a value that would be lost is a warning:

| Diagnostic | Severity | Reports |
| --- | --- | --- |
| `COHORM0001` | Error | The class, or a type that contains it, is not `partial` |
| `COHORM0002` | Error | The class is generic, static, file-local or nested in a generic type |
| `COHORM0003` | Error | A property would store an entity or the model of one as a value, or a value object that leads to one or contains itself. The message says what to declare, to list or to mark instead |
| `COHORM0004` | Error | A value object cannot be stored and restored. It is an interface or abstract, or its properties cannot be read and set again, and there is not one type that it casts to and from |
| `COHORM0005` | Warning | A property of another project holds a value, but it has no setter that this project can see. It is not stored |
| `COHORM0006` | Error | A relationship has no setter that this project can see, so a query could not fill it |
| `COHORM0007` | Warning | The type of a property is unknown when the generator runs, because its model is not listed, its assembly is not referenced or another generator writes it. It is not stored. In a listed model it is `COHORM0008` |
| `COHORM0008` | Error | No entity can be written from a model. The message has the reason and says what to do |
| `COHORM0009` | Warning | A generated cast, to the model or to the entity, cannot set a property that holds a value or leads to an entity. The cast loses it |
| `COHORM0010` | Error | A property hides one of a base class, so one object would have two values under one name |
| `COHORM0011` | Error | No constructor takes every value of the entity that has no setter, or each one asks for something else than its values. The message names the values |

Where leaving the value out is right, `#pragma warning disable` with the id silences the warning. It goes on the line
before the class, or before the mark of the assembly. `COHORM0007` is reported at the property. When the class inherits
it from a class of the same project, the line goes before that property.

The generator says nothing about a class without the mark. Where a model builder is given such a class, the compiler
reports `CS0311` and names `IOrmEntity<T>`.

## Delivery

`Assimalign.Cohesion.Orm` carries the generator, so an application that references a database package such as
`Assimalign.Cohesion.Database.Sql.Orm` has it as well. A project in this repository references projects and not
packages, so one that declares entities names the generator:

```xml
<ItemGroup>
	<CohesionAnalyzerReference Include="Assimalign.Cohesion.SourceGeneration.Orm" />
</ItemGroup>
```

See [DESIGN.md](DESIGN.md) for how a class is read, how one is written from a model, what is refused, and what the
generator cannot see.
