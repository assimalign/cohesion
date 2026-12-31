# Assimalign.Cohesion.Database.Graph.Orm

## Summary

Reads and saves the entities of an application in a Cohesion Graph database. The application derives a context from
`GraphOrmContext`. The context declares which label each entity maps to. A relationship is an edge, and an edge that
carries data has a class of its own.

The model describes a database that exists. A context creates neither an index nor a graph type.

## A context

With the entities from the [overview of the base
package](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md):

```csharp
public sealed class UserContext : GraphOrmContext
{
    public UserContext(GraphClient client)
        : base(client)
    {
    }

    public GraphOrmEntitySet<UserEntity> Users => Set<UserEntity>();

    public GraphOrmEntitySet<UserNotificationEntity> Notifications => Set<UserNotificationEntity>();

    protected override void ConfigureModel(GraphModelBuilder model)
    {
        model.Node<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
        model.Node<UserNotificationEntity>();
    }
}
```

An application has one `GraphClient`, which keeps the open connections. It creates a context for each unit of work, such
as a request:

```csharp
await using UserContext db = new(client);
```

`db.Model.ToString()` writes one line for each node and each edge:

```
(:User {id, infoGivenName, infoSurname}) key (id)
(:UserNotification {id, message}) key (id)
(:User)-[:NOTIFICATIONS]->(:UserNotification)
```

**Every key needs an index.** Queries and saves find a node by its key. Without an index they read all nodes with the
label for each one that they look for, and in a larger graph [a save fails then](./DESIGN.md#what-it-costs):

```gql
CREATE INDEX FOR (n:User) ON (n.id)
CREATE INDEX FOR (n:UserNotification) ON (n.id)
```

**The context keeps a key unique, and not the database.** A save looks for the key in the same statement that adds the
node, so two contexts cannot add one user twice. A program that writes GQL of its own does the same with `MERGE` instead
of `INSERT`.

### The model

`db.Model` is a `GraphOrmModel`: the nodes and the edges, and for each entity which of them it is. The queries and saves
work with the same objects. An application can read them too, for example to find the property of a node:

```csharp
GraphOrmEntity user = db.Model.Entities.Single(entity => entity.Type == typeof(UserEntity));

string label = user.Node!.Label; // User
GraphOrmProperty surname = user.Node.Properties.Single(stored => stored.Member.Name == "Info.Surname"); // infoSurname
GraphOrmEdge edge = user.Navigations.Single().Edge; // NOTIFICATIONS
```

| Class | [Layer](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#one-neutral-model-and-a-model-of-its-own-for-each-database) | What it adds to the [neutral model](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#the-neutral-model) |
| --- | --- | --- |
| `GraphOrmModel` | Both | `Nodes` and `Edges` |
| `GraphOrmEntity` | Application | The `Node` of the entity, or the `Edge` when it is [an edge with data](#an-edge-with-data) |
| `GraphOrmNavigation` | Application | The `Edge` that it follows |
| `GraphOrmNode` | Data | `Label` and `Properties`, and the `Entity` |
| `GraphOrmEdge` | Data | `Name`, and the two ends `From` and `To`. When it carries data, also the `Entity` and its `Properties` |
| `GraphOrmProperty` | Data | `Name`, and the `Member` of the entity |

### How values are stored

| In C# | In the graph |
| --- | --- |
| `string`, `char`, `Guid` | A text |
| `bool` | `TRUE` or `FALSE` |
| Whole numbers | A whole number. A `ulong` is a decimal, because it can be too large for the others |
| `decimal`, `double`, `float` | A number of the same type |
| An enum | Its number |
| `DateTime`, `DateTimeOffset` | A text in UTC, such as `2026-03-04T05:06:07.0000000Z` |
| `DateOnly`, `TimeOnly` | A text, such as `2026-03-04` |
| `TimeSpan` | The number of its ticks |
| `byte[]` | A Base64 text |
| A value object | A property for each of its values |
| A related entity, or a list of them | Edges |
| `null` | No property |

- **A list of values is refused**, such as a `List<string>`. A property cannot hold one yet
  ([#2149](https://github.com/assimalign/cohesion/issues/2149)).
- **A node holds at most 16 MiB** together with the names of its properties, and an edge as well. A query
  that reads the node reads all of it, so a photo is better kept in another place.
- **A number with a point is a `double` in GQL.** A program that writes a `decimal` says so, as in
  `CAST(99.99 AS DECIMAL)`. The database compares the two exactly, and `99.99` is not the same number in both.

## An edge with data

The edge class refers to both of its ends, and each end can lead to its edges:

```csharp
[OrmEntity]
public sealed partial class PersonEntity
{
    public Guid Id { get; set; }

    public List<FollowsEntity>? Following { get; set; }

    public List<FollowsEntity>? Followers { get; set; }
}

[OrmEntity]
public sealed partial class FollowsEntity
{
    public PersonEntity? Follower { get; set; }

    public PersonEntity? Followed { get; set; }

    public DateTimeOffset Since { get; set; }
}
```

```csharp
GraphModelBuilder model = new();

model.Node<PersonEntity>();
model.Edge<FollowsEntity>(follows =>
{
    follows.From(f => f.Follower, p => p.Following);
    follows.To(f => f.Followed, p => p.Followers);
});

IOrmModel built = model.Build();
```

```
(:Person {id}) key (id)
(:Person)-[:FOLLOWS {since}]->(:Person) key (from, to)
```

The key of this edge is its two ends, so one person follows another once. An edge class with an `Id` can have several
edges between the same two nodes. `HasVersion` works for an edge
[as for any entity](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md#changes-by-others).

An edge class is an entity like any other. It has a set, and `Include` loads its ends:

```csharp
db.Follows.Add(new FollowsEntity { Follower = ada, Followed = grace, Since = DateTimeOffset.UtcNow });
await db.SaveChangesAsync();

List<FollowsEntity> newest = await db.Follows
    .Where(f => f.Followed!.Id == grace.Id)
    .OrderByDescending(f => f.Since)
    .Take(10)
    .Include(f => f.Follower)
    .ToListAsync();
```

A relationship without data needs no class. It is declared on the node, as in every other database:

```csharp
model.Node<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts).ToEdge("TAGGED"));
```

## Queries

A query is one statement, however many relationships it includes. Values and variables are sent as parameters.

```csharp
List<UserEntity> users = await db.Users
    .Where(u => u.Info!.Surname == surname && u.Notifications!.Any())
    .OrderBy(u => u.Info!.GivenName)
    .Take(20)
    .Include(u => u.Notifications!.OrderByDescending(n => n.Id).Take(5))
    .ToListAsync();
```

`Where`, `OrderBy` and `Select` can use [the same parts of C# as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#queries), except `IndexOf`, `Trim`, `TrimStart` and
`TrimEnd` on a text, and `HasFlag` and `&` on an enum. GQL, the language of this database, has nothing that does the
same, and a query with one of them throws a `NotSupportedException`.

**What is missing counts as `null`**, as in SQL. `n.User!.Info!.Surname != "Ada"` is true for a notification without a
user.

**A node without a required value is an error.** The query names the property instead of making up a value. When a class
gets a new property, make it nullable, or give the stored nodes a value first:

```gql
MATCH (n:User) WHERE n.level IS NULL SET n.level = 0
```

**A property that queries look for needs an index** when there are many nodes. `==` uses an index like that of the key,
and `StartsWith`, `EndsWith` and `Contains` use a text index. `<`, `>` and an order cannot use one:

```gql
CREATE INDEX FOR (n:User) ON (n.infoSurname)
CREATE TEXT INDEX FOR (n:UserNotification) ON (n.message)
```

## Saving

```csharp
UserEntity? user = await db.Users.FindAsync([id]);
user!.Info = new UserInfo("Ada", "Lovelace");

db.Notifications.Add(new UserNotificationEntity { Id = Guid.NewGuid(), Message = "Welcome", User = user });
db.Notifications.Remove(old);

int saved = await db.SaveChangesAsync();
```

[Everything about saving in SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#saving) that does not need
a foreign key holds here as well. The save finds what changed in the loaded entities, writes only those properties, and
stores everything together or not at all. A relationship is an edge, and that makes a difference:

- **Load a relationship before you end it.** A node does not know what it is related to. `notification.User = null` ends
  the relationship when the query included the user. Otherwise it is `null` already, and nothing changes.
- **A node never needs a relationship.** A notification that is taken out of `user.Notifications` stays without a user.
  An edge class always needs both ends.
- **An entity cannot be removed while others lead to it**, also over edges that the model does not have. The save fails
  with `StillReferenced`. Remove the notifications of a user together with the user.
- **An edge that gets another end becomes a new edge.** The save removes the stored one, and with it the properties that
  the class does not have. Every other change keeps those.

A save that fails throws an `OrmException` with [the same codes as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#when-a-save-fails). A query that fails throws the
`GraphClientException` of the client.

## Coming from Entity Framework

The [table for SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#coming-from-entity-framework) holds for
a graph as well, and this comes on top:

| Entity Framework | Here |
| --- | --- |
| A class for a join table, such as `Enrollment` | The same class, declared with `Edge` |
| A property for a foreign key, such as `UserId` | None. Such a property would be a value of its own that does not follow the relationship |
| `OnDelete(DeleteBehavior.Cascade)` | None. Remove what depends on an entity in the same save |

## Dependencies

- `Assimalign.Cohesion.Orm`, the base.
- `Assimalign.Cohesion.Database.Graph.Client`, which runs the statements and keeps the connections.

See [DESIGN.md](./DESIGN.md) for the conventions, how queries and saves work, what the builder refuses, and what is not
here yet.
