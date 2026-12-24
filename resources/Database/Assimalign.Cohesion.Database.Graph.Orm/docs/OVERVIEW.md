# Assimalign.Cohesion.Database.Graph.Orm

## Summary

Maps entity classes to the nodes and edges of a Cohesion Graph database. `GraphModelBuilder` maps an
entity to a node and a relationship to an edge. An edge can carry data, and then it has a class of its
own.

## Usage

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

`built.ToString()` writes one line for each node and each edge:

```
(:Person {id}) key (id)
(:Person)-[:FOLLOWS {since}]->(:Person) key (from, to)
```

The key of this edge is its two ends, so one person follows another once. An edge class with an `Id` can have several
edges between the same two nodes.

A relationship without data needs no class. It is declared on the node, as in every other database:

```csharp
model.Node<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts).ToEdge("TAGGED"));
```

## Dependencies

- `Assimalign.Cohesion.Orm`, the base.
- `Assimalign.Cohesion.Database.Graph.Client`, which will run the queries. Nothing calls it yet.

See [DESIGN.md](./DESIGN.md) for the conventions and what the builder refuses.
