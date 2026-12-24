# Assimalign.Cohesion.Database.Graph.Orm: design

## Design intent

Keep the entity classes the same as for every other database, and let the relationship itself be
something that is stored. That is what a graph has and the other databases do not.

## Where it sits

This package references the base and the client of its database. An arrow means "references".

```mermaid
flowchart LR
    GraphOrm["Database.Graph.Orm (this package)"] --> Root["Orm (base)"]
    GraphOrm --> GraphClient["Database.Graph.Client"]
```

This package adds the edge that carries data. Everything else comes from the base.

## Conventions

| What | Default name | Example | Replaced with |
| --- | --- | --- | --- |
| Label | The class without its `Entity` suffix | `UserEntity` maps to `:User` | `Node<T>(label, ...)` |
| Property | Camel case, with a value object's path joined | `Info.GivenName` maps to `infoGivenName` | `Member(...).HasName(name)` |
| Edge without data | The property that declares it, in upper snake case | `LikedPosts` maps to `:LIKED_POSTS` | `ToEdge(name)` |
| Edge with data | The class without its `Entity` suffix, in upper snake case | `FollowsEntity` maps to `:FOLLOWS` | `ToEdge(name)` |

An edge runs from the entity that declares the relationship to the other one, or from `From` to `To`.

## Decisions

### An edge with data is a class, and not a node

`Edge<TEdge>` maps a class to an edge. The class has a property for each end, so it is the same class that SQL
maps to a table with two foreign keys. In the neutral model it is an entity with two relationships in both
databases, and only this package knows that it is stored as an edge.

Its key is found by its name, as that of every entity, and an edge without one is keyed by its two ends. That is one
edge for each pair of nodes. An edge that can repeat, such as a transfer between two accounts, needs an `Id`, or a
`HasKey` with what makes it different.

### An edge has two ends and nothing else

`Edge` takes `From` and `To` in one callback and refuses an edge without either. The property on a node
that leads to its edges is optional, because a node does not have to know every edge that touches it. It is a
list, also where a node has one such edge at most: nothing in the database holds it to one.

An edge class cannot have a third relationship, and no other class can refer to it. An edge connects two
nodes, and the engine does not let it be the end of another edge. A class that needs more is a node.

### A node keeps no references

The base lets a reference be part of a key, which is how SQL keys a table between two others. A node
stores nothing about its edges, so a key made of references is refused. The message points to `Edge`,
which is what such a class usually is.

A property that repeats the key of the other node, such as `CourseId` beside `Course`, is not taken for the relationship
as it is in SQL and Documents. It is stored in the node beside the edge, and nothing keeps the two equal. Setting only
the `CourseId` creates no edge.

### A property tells the classes of one label apart

Several node classes can have one label. They need [a
discriminator](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#several-classes-in-one-place-need-a-discriminator), and it
is a property of the node, as in every other database.

- **Why not a second label.** Reading `:Email` is faster than reading `:Notification` with a `kind`. But a graph type,
  which is how a schema declares the graph, allows a second label only for an abstract base class, and it refuses edges
  to one (`CG03011`). A property works with every schema.
- **An edge class has none.** Its name tells it apart, and so do its ends.

## What the builder refuses

- An edge without a `From` or a `To` end.
- An edge class with another relationship.
- A node whose key contains a reference.
- Two edges with one name that run from the same node class to the same node class. The message asks for `ToEdge`. A
  node of a derived class counts as one of its base too, because its objects have the edges of both.
- Node classes with one label that do not tell their nodes apart, and a node class that derives from an edge class.
- Two values of one node or of one edge with the same property name. Case counts.

One edge name between other nodes, or in the other direction, is allowed, because the ends tell the edges apart.

## What the engine asks of the queries

The contracts of the base were tried on the real engine with code that was thrown away (2026-12-22). Everything
worked. The next step has to know this:

- **A save is one statement**, whatever it contains, and so is an `Include` of any depth. The statement is
  stored completely or not at all, so a save needs no transaction.
- **The engine has no key constraint.** Two nodes with one key are accepted. The save has to look for an existing
  node in the same statement, and so has every reference to a node that is not there.
- **A list holds at most 65,536 values**, counted over everything in it. An `Include` of 10,000 notifications with
  four properties each worked, and one of 15,000 failed.
- **It has no type for a `Guid` or a date.** Both have to be stored as text whose order is the order of the
  values.

A label with several classes was tried in the same way (2026-12-23):

- **An `Add` sets the discriminator in `ON CREATE`**, and not in the braces of the `MERGE`. There it created a second
  node with the same key. For an update and a removal it belongs in the braces.
- **The key comes before the discriminator** in a condition. The other way around the engine used the index of the
  discriminator and took twenty times as long.

## Not here yet

- More than one label on a node.
- Everything in the ["Not here yet" list of the base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).
