using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.Graph.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Declares graph nodes and edges.
/// </summary>
/// <remarks>
/// By default a node is labeled after its class without the <c>Entity</c> suffix, a property is named in camel
/// case (<c>infoSurname</c>), and an edge after the property or edge class that declares it, in upper snake case.
/// An edge runs from the declaring entity to the related one.
/// </remarks>
public sealed class GraphModelBuilder : OrmModelBuilder
{
    private readonly Dictionary<Type, (string From, string To)> _edges = [];
    private readonly Dictionary<Type, EntityAccessor> _accessors = [];

    /// <summary>
    /// Initializes a builder for graph nodes and edges.
    /// </summary>
    public GraphModelBuilder()
    {
    }

    /// <summary>
    /// Declares an entity with a node label named after its class.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="configure">Optional declarations for the key, values and relationships.</param>
    /// <exception cref="InvalidOperationException">The entity is already declared or the model is built.</exception>
    public void Node<TEntity>(Action<OrmEntityBuilder<TEntity, GraphEdgeBuilder>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => AddNode(label: null, configure);

    /// <summary>
    /// Declares an entity with the selected node label.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="label">The node label in the database.</param>
    /// <param name="configure">Optional declarations for the key, values and relationships.</param>
    /// <exception cref="ArgumentNullException"><paramref name="label"/> is null.</exception>
    /// <exception cref="ArgumentException">The label is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared or the model is built.</exception>
    public void Node<TEntity>(string label, Action<OrmEntityBuilder<TEntity, GraphEdgeBuilder>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        AddNode(label, configure);
    }

    /// <summary>
    /// Declares an entity as an edge carrying its own values between two nodes.
    /// </summary>
    /// <typeparam name="TEdge">The edge class.</typeparam>
    /// <param name="configure">The declarations for both ends and any key and property names.</param>
    /// <returns>The builder for naming the edge.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The class is already declared, an end is missing, the edge class has more than two relationships, or the model is built.</exception>
    public GraphEdgeBuilder Edge<TEdge>(Action<GraphEdgeBuilder<TEdge>> configure)
        where TEdge : class, IOrmEntity<TEdge>
    {
        ArgumentNullException.ThrowIfNull(configure);
        GraphEdgeBuilder<TEdge> edge = new(this);
        _accessors.Add(typeof(TEdge), new EntityAccessor<TEdge>());
        configure(edge);
        (GraphEdgeBuilder from, GraphEdgeBuilder to) = edge.GetEnds();
        if (TEdge.Navigations is { Count: > 2 } properties)
        {
            string extra = properties.First(name => name != from.Navigation.Name && name != to.Navigation.Name);
            string type = typeof(TEdge).Name;
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExtraEdgeRelationship,
                type, type, extra));
        }

        _edges.Add(typeof(TEdge), (from.Navigation.Name, to.Navigation.Name));
        return from;
    }

    /// <summary>
    /// Uses both ends of an edge when it has neither a declared key nor a conventional identifier.
    /// </summary>
    /// <param name="entity">The node or edge class.</param>
    /// <param name="declared">The distinct parts selected by <c>HasKey</c>, or an empty list.</param>
    /// <returns>The declared or conventional key, both edge ends or an empty list for a node without a key.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    protected override IReadOnlyList<IOrmTypeMember> GetKey(IOrmEntityType entity, IReadOnlyList<IOrmTypeMember> declared)
    {
        var key = base.GetKey(entity, declared);
        return key.Count == 0 && _edges.TryGetValue(entity.Type, out var ends)
            ? [entity.Navigations.First(end => end.Name == ends.From), entity.Navigations.First(end => end.Name == ends.To)] : key;
    }

    /// <summary>
    /// Builds the database layout from the validated entity declarations.
    /// </summary>
    /// <param name="model">The validated model of classes and relationships.</param>
    /// <returns>The model with graph nodes and edges.</returns>
    /// <exception cref="InvalidOperationException">A node key contains a relationship, an edge has an extra relationship,
    /// two edges between the same nodes share a name, two entities share a node label, property names collide, or the
    /// database has no property of the type of a value.</exception>
    protected override IOrmModel CreateModel(IOrmModel model)
    {
        GraphOrmModel built = new(model);
        List<GraphOrmNode> nodes = [];
        foreach (GraphOrmEntityType entity in built.Entities.Where(entity => !_edges.ContainsKey(entity.Type)))
        {
            if (entity.Key.OfType<IOrmEntityNavigation>().FirstOrDefault() is { } reference)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NodeKeyInvalid, entity.Type.Name, reference.Name));
            }

            entity.Node = new GraphOrmNode(GetName(entity.Declaration, name => name), entity, CreateProperties(entity));
            nodes.Add(entity.Node);
        }

        foreach (var place in nodes.GroupBy(node => node.Label))
        {
            EnsureOneEntity(place.Key, place.Select(node => node.Entity));
        }

        List<GraphOrmEdge> edges = [];
        foreach (GraphOrmNavigation navigation in built.Relationships)
        {
            if (_edges.ContainsKey(navigation.Target.Type))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExtraEdgeRelationship,
                    navigation.Target.Type.Name, navigation.Source.Type.Name, navigation.Name));
            }

            GraphOrmEntityType entity = navigation.Source;
            if (!_edges.TryGetValue(entity.Type, out var ends))
            {
                AddEdge(new GraphOrmEdge(GetEdgeName(navigation, navigation.Name), navigation.Inverse, navigation, null, []));
            }
            else if (navigation.Name == ends.From)
            {
                entity.Edge = new GraphOrmEdge(GetEdgeName(navigation, entity.Name), navigation,
                    entity.Navigations.First(end => end.Name == ends.To), entity, CreateProperties(entity));
                AddEdge(entity.Edge);
            }
        }

        foreach (var group in edges.GroupBy(edge => (edge.Name, edge.From.Target, edge.To.Target)))
        {
            if (group.Take(2).ToArray() is [var first, var second])
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EdgeRepeated,
                    Describe(first), Describe(second), first.Name));
            }
        }

        built.Nodes = nodes.AsReadOnly();
        built.Edges = edges.AsReadOnly();
        built.Maps = EntityMap.Create(built, _accessors);
        return built;

        // The edge of an edge class has four navigations: from both nodes to the class, and back.
        void AddEdge(GraphOrmEdge edge)
        {
            edges.Add(edge);
            edge.From.Edge = edge;
            edge.From.Inverse.Edge = edge;
            edge.To.Edge = edge;
            edge.To.Inverse.Edge = edge;
        }

        static string Describe(GraphOrmEdge edge) => edge.Entity?.Type.Name ?? $"{edge.To.Source.Type.Name}.{edge.To.Name}";
    }

    private string StoredName(IOrmTypeMember member)
        => GetName(member) ?? JsonNamingPolicy.CamelCase.ConvertName(member.Name.Replace(".", "", StringComparison.Ordinal));

    private IReadOnlyList<GraphOrmProperty> CreateProperties(IOrmEntityType entity)
    {
        EnsureUniqueNames(entity, entity.Values, StoredName, StringComparer.Ordinal);
        return [.. entity.Values.Select(member => new GraphOrmProperty(StoredName(member), member))];
    }

    private string GetEdgeName(GraphOrmNavigation navigation, string name)
        => GetName(navigation.Declaration) ?? JsonNamingPolicy.SnakeCaseUpper.ConvertName(name);

    private void AddNode<TEntity>(string? label, Action<OrmEntityBuilder<TEntity, GraphEdgeBuilder>>? configure)
        where TEntity : class, IOrmEntity<TEntity>
    {
        OrmEntityBuilder<TEntity, GraphEdgeBuilder> node = new(this, label, (navigation, setName) => new GraphEdgeBuilder(navigation, setName));
        _accessors.Add(typeof(TEntity), new EntityAccessor<TEntity>());
        configure?.Invoke(node);
    }
}
