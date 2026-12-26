# Assimalign.Cohesion.Database.Graph.Orm: design

## Design intent

Read and save the entities of an application in a Graph database. The entity classes are the same as for every other
database, and the relationship itself is something that is stored. That is what a graph has and the other databases do
not.

An application should find the same context here as [for
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md). The tests of the queries and of the saves are one
source for every database with a context. This document says what is different, and why.

## Where it sits

This package references the base and the client of its database. An arrow means "references".

```mermaid
flowchart LR
    GraphOrm["Database.Graph.Orm (this package)"] --> Root["Orm (base)"]
    GraphOrm --> GraphClient["Database.Graph.Client"]
```

## Conventions

| What | Default name | Example | Replaced with |
| --- | --- | --- | --- |
| Label | The class without its `Entity` suffix | `UserEntity` maps to `:User` | `Node<T>(label, ...)` |
| Property | Camel case, with a value object's path joined | `Info.GivenName` maps to `infoGivenName` | `Member(...).HasName(name)` |
| Edge without data | The property that declares it, in upper snake case | `LikedPosts` maps to `:LIKED_POSTS` | `ToEdge(name)` |
| Edge with data | The class without its `Entity` suffix, in upper snake case | `FollowsEntity` maps to `:FOLLOWS` | `ToEdge(name)` |

An edge runs from the entity that declares the relationship to the other one, or from `From` to `To`.

## The model

### An edge with data is a class, and not a node

`Edge<TEdge>` maps a class to an edge. The class has a property for each end, so it is the same class that SQL maps to a
table with two foreign keys. In the neutral model it is an entity with two relationships in both databases, and only
this package knows that it is stored as an edge.

Its key is found by its name, as that of every entity, and an edge without one is keyed by its two ends. That is one
edge for each pair of nodes. An edge that can repeat, such as a transfer between two accounts, needs an `Id`, or a
`HasKey` with what makes it different.

### An edge has two ends and nothing else

`Edge` takes `From` and `To` in one callback and refuses an edge without either. The property on a node that leads to
its edges is optional, because a node does not have to know every edge that touches it. It is a list, also where a node
has one such edge at most: nothing in the database holds it to one.

An edge class cannot have a third relationship, and no other class can refer to it. An edge connects two nodes, and the
engine does not let it be the end of another edge. A class that needs more is a node.

### A node keeps no references

The base lets a reference be part of a key, which is how SQL keys a table between two others. A node stores nothing
about its edges, so a key made of references is refused. The message points to `Edge`, which is what such a class
usually is.

A property that repeats the key of the other node, such as `CourseId` beside `Course`, is not taken for the relationship
as it is in SQL and Documents. It is stored in the node beside the edge, and nothing keeps the two equal. Setting only
the `CourseId` creates no edge.

### A label holds one class

Two node classes with one label are refused, because nothing would tell their nodes apart. A class that derives from
another entity has a label and edges of its own. A second label for each class would not help: a graph type, which is
how a schema declares the graph, allows one only for an abstract base class, and it refuses edges to that one
(`CG03011`).

## What the builder refuses

- An edge without a `From` or a `To` end.
- An edge class with another relationship.
- A node whose key contains a reference.
- Two edges with one name that run from the same node class to the same node class. The message asks for `ToEdge`.
- Two node classes with one label.
- Two values of one node or of one edge with the same property name. Case counts.
- A value that no property can have, such as a list or a `Uri`.

One edge name between other nodes, or in the other direction, is allowed, because the ends tell the edges apart.

## The context

`GraphContext` has the members of `SqlContext`, and for the same reasons: it is [an abstract
class](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#an-abstract-class-as-in-entity-framework), it needs [no
factory and no pool](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#no-factory-and-no-pool-of-contexts)
because `GraphClient` keeps the connections, and it [remembers what it
loaded](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#the-context-remembers-what-it-loaded). Most of the
code behind it is [source that the packages
share](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#what-the-contexts-share-is-source-and-not-a-base-class).

## Queries

### One statement for a query and everything it includes

One related entity is in the row of the entity that leads to it. A list has rows of its own: a nested query runs for
each entity and returns the entity and its list below each other, each row with the number of its part. This is the
query for users with their notifications:

```gql
MATCH (n0:"User") WHERE n0."level" = @p0
CALL (n0) {
    RETURN 0 AS p, [n0."id", n0."infoGivenName", n0."infoSurname", n0."level"] AS r
    UNION ALL
    MATCH (n0)-[:"NOTIFICATIONS"]->(n1:"UserNotification") RETURN 1 AS p, [n1."id", n1."message", n0."id"] AS r
}
RETURN p, r
```

- **Why not a row for each user with a list of notifications in it.** A list in a result holds at most 65,536 values,
  and 15,000 notifications with four properties are more. The list was faster by a fifth at most.
- **Why not a statement for each relationship.** Each one takes a round trip, and somebody can change the data in between.

### A query starts where the database finds few nodes

The engine starts a pattern where it expects the fewest nodes, and it uses an index only for the conditions of that
pattern. A condition one clause later comes after all nodes were read. For one node out of 10,000 that took 29 ms
instead of 0.35 ms. So the conditions decide how a query begins:

- **A condition on a related entity puts it into the first pattern.** `o.Customer!.Id == id` becomes `MATCH
  (n0:"Order")<-[:"ORDERS"]-(n1:"Customer") WHERE n1."id" = @p0`, which reads the edges of one customer. Without a
  condition, or with one that is also true for an order without a customer, such as `o.Customer!.Name != name`, it is an
  `OPTIONAL MATCH` behind the order.
- **Known keys are looked up one by one.** `ids.Contains(u.Id)` becomes a `MATCH` for each key, joined with `UNION ALL`,
  because the engine uses no index for `IN`. At about 15,000 keys such a statement is too long for it, so more than
  5,000 are an `IN` that compares every node with the list.
- **An index helps with `==`, and a text index with a part of a text.** A range or an order reads all nodes with the
  label.

### GQL evaluates an expression, or the query is refused

The rules are [those of the context for
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#sql-evaluates-an-expression-or-the-query-is-refused), and
the tests evaluate the same conditions in C# and in all three languages.

- **A date is a text of a fixed width in UTC**, and its parts are calculated from the characters, [as in
  Documents](../../Assimalign.Cohesion.Database.Documents.Orm/docs/DESIGN.md#oql-evaluates-an-expression-or-the-query-is-refused).
- **A `double` never equals a `decimal` that only prints the same.** The engine compares the exact numbers. What the
  context stores always has the type of the property. `INSERT (:Product {price: 99.99})` of another program stores a
  `double`, and `p.Price == 99.99m` does not find it.

### Values are read strictly

A value that the property cannot take without a loss, and a required value that is missing, fail the query, [as in
Documents](../../Assimalign.Cohesion.Database.Documents.Orm/docs/DESIGN.md#values-are-read-strictly).

So does a second edge where the model has one related entity. The context never adds one, but another program can. An
order with two customers comes twice from a query that looks at the customer, and `Include` names the relationship and
the number of edges in its error.

## Saving

A save finds its changes and repeats itself [as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#saving). It writes them in another way.

### A save is one statement

Each kind of change is a part of it, with a parameter that has a row for each node or edge. This one changes the surname
of users and the message of notifications:

```gql
CALL () {
    FOR s IN @p0 MERGE (n:"User" {"id": s[0]})
    ON CREATE SET n."id" = 2/0
    ON MATCH SET n."infoSurname" = s[1]
}
CALL () {
    FOR s IN @p1 MERGE (n:"UserNotification" {"id": s[0]})
    ON CREATE SET n."id" = 2/0
    ON MATCH SET n."message" = s[1]
}
```

- **The engine stores a statement completely or not at all**, so it needs no transaction.
- **It waits for its turn before it reads.** One transaction writes at a time in the whole database. A statement of its
  own sees what the one before it stored, and has nothing to repeat. A transaction with two statements can have read the
  same user before that. With eight writers it had 303 conflicts in 800 saves, and the single statement had none.
- **A very large save is divided**, above 10,000 rows or 12 MiB, and then it is a transaction. The engine takes 16 MiB
  in a request and limits the work for a statement.

### `MERGE` finds a node, and a division by zero stops the save

`MERGE` is the only clause that uses an index for a value from a row. With `MATCH`, 100 users out of 10,000 were too
much for one statement. So everything starts with a `MERGE`, also a change, which must not create anything.

GQL has no way to raise an error either. What must not happen divides by zero: a changed user that is not there would
get `2/0` for its key. The engine reports the position of the division, which tells the class, and the number before the
slash is the `OrmErrorCode`.

### What goes comes first

1. Edges are removed: those of relationships that ended or changed, and the references and many-to-many pairs of a
   removed node.
2. Nodes are removed. One that still has an edge stops the save, because something else leads to it.
3. Nodes are added and changed.
4. Edges are added and changed.

A new entity can take the key or the place of one that goes in the same save, and new entities can refer to each other
in a circle.

### The context checks what the database does not

The engine has no unique keys, and it lets a node have any number of edges. So each part checks its own result:

- **A new node** must not find one with its key.
- **A new edge** must find both of its nodes. In a one-to-one relationship, the other node must have only this one
  afterwards.
- **A new edge with data** must be the only one with its key at its node.
- **The `Id` of an edge class is not checked.** No index leads to an edge by its key, so the engine would have to read
  all edges of the type. Use a `Guid` there.

### An edge is found at one of its nodes

The save finds the node at the `From` end by its key and reads the edges of the type there once, however many of them
changed. With 10,000 edges at a node, it took 85 ms to change one of them and 144 ms to change 1,000. So `From` should
be the end with fewer edges: an order has few lines, and a product has many.

When the context does not know this node, because the entity came from `Update` without it, the other end is used. With
neither, the save reads every edge of the type.

### Only what changed is written

- **A property without a member stays as it is**, so several applications can share a node.
- **A reference is written only when it changed.** A node does not know its references, so the context asks for one only
  when a query includes it, and an unknown one stays as it is.
- **A many-to-many list is changed, and not replaced.** The save removes and adds the pairs that this context changed. A
  pair that somebody else added in the meantime is not stored twice.
- **An edge cannot get another end.** A new one takes its place, with every value of the class. When the context does
  not know them all, because the entity came from a model without some of them, the save is refused.

### A version is compared where it is written

```gql
CALL () {
    FOR s IN @p0 MERGE (n:"User" {"id": s[0]})
    ON CREATE SET n."id" = 2/0
    ON MATCH SET n."infoSurname" = s[1],
        n."version" = CASE WHEN n."version" = s[3] THEN s[2] ELSE 9/0 END
}
```

[What a version is](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#a-version-is-a-number-that-the-save-writes)
does not depend on the database. Another number divides by zero, like everything else that must not happen. So the
answer already tells `Outdated` from `NotFound`, and the save has nothing to ask afterwards.

An edge with data can have a version as well. A save that gives it another end puts a new edge in its place, so a later
save does not find the old one. It fails with `NotFound`, and not with `Outdated`.

### Which error says what

| The answer of the engine | `Code` |
| --- | --- |
| A division by zero at one of the marks (`CG02013`) | The code of the mark: `AlreadyExists`, `NotFound`, `StillReferenced`, `ReferenceNotFound`, `Outdated` |
| Another transaction changed the same node or edge, at every attempt (`CG04007`, `CG04024`, `CK04015`) | `Conflict` |
| It refuses the connection, or cannot be reached | `Unavailable` |
| The connection broke during the last statement, or the commit was not confirmed (`CG06012`) | `OutcomeUnknown` |
| Anything else, such as a node that is too large, or a value that a graph type refuses (`CG03003`) | `Unknown` |

A missing required value is `ValueMissing`, and it is found before anything is sent.

## What it costs

Measured on 2026-12-25 with NativeAOT and the engine in the same process, so without a network. Each number is a median.

| Work | With the client | With a context |
| --- | --- | --- |
| Find a node by its key | 0.13 ms | 0.23 ms |
| Add a node | 0.14 ms with `INSERT`, 0.31 ms when it checks the key | 0.46 ms |
| Find a node, change a property and save | | 0.85 ms |
| One customer with 3 orders and their 6 lines | | 0.92 ms |
| A page of 20 out of 3,000, with three conditions, a join and an order | 21 ms | 20 ms |
| Read 1,000 nodes | 8.1 ms | 9.1 ms |
| Read 10,000 nodes and edges of three classes | 110 ms in three queries | 290 ms in one |

- **The key of every node needs an index.** Among 10,000 nodes without one, adding 90 nodes took 1.7 s, and adding 100
  failed. A key of several values needs one index, on the value that differs most. `MERGE` can take another one that has
  an index too, and 100 lookups among 20,000 nodes failed then.
- **A statement can look at a million nodes and edges**, and fails above that (`CG05004`). A condition without an index
  looks at every node with the label. With 100,000 of them that took a quarter of a second.
- **The time of a large save grows with its size and not with the graph.** 50,000 new nodes took 5 s, and 50,000 new
  orders of one customer 14 s, also when this customer had 150,000 orders already.
- **An `Include` can be large.** One customer with 200,000 orders took 5 s.
- **A list in a query can have 65,535 values**, as in `ids.Contains(u.Id)`. The client refuses a longer one.
- **A save compares about 1,300 entities in a millisecond.** With 10,000 loaded entities a single change takes 9 ms, so
  a long job should create a new context now and then.

## AOT posture

As [in SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#aot-posture), nothing looks a member up at run
time, and no code is generated then.

[`Assimalign.Cohesion.Database.Graph.Orm.AotSample`](../samples/Assimalign.Cohesion.Database.Graph.Orm.AotSample/Program.cs)
saves, queries and changes a small shop on the engine. `.github/workflows/resource-database.yml` publishes it with
NativeAOT, where every trim or AOT warning is an error, and runs it.

## Not here yet

- **A path of any length**, such as everybody who can be reached over `:FOLLOWS`. A condition can follow the
  relationships as far as it names them. For more, send a statement of your own through the `GraphClient`.
- **A list of values in a node** ([#2149](https://github.com/assimalign/cohesion/issues/2149)). It waits for the engine.
- More than one label on a node.
- **An enum that is stored by its name.** It is a number, and the builder has no verb for anything else.
- What a context for SQL [cannot do either](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#not-here-yet):
  keys that the database generates, a transaction around several saves, functions of a whole query such as `Max`, and a
  list in a `Select`.
- Everything in the ["Not here yet" list of the
  base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).
