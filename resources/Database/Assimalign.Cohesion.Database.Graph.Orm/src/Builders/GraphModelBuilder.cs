using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.Graph.Orm.Internal;
using Assimalign.Cohesion.Orm;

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
    private readonly Dictionary<IOrmEntityType, (IOrmEntityNavigation From, IOrmEntityNavigation To)> _edges = [];

    /// <summary>
    /// Initializes a builder for graph nodes and edges.
    /// </summary>
    public GraphModelBuilder()
    {
    }

    /// <summary>
    /// Stores the entity in the same place as its base class when the base is declared too,
    /// or else in a place named after the class.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, the node derives from an edge, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Node<TEntity>(Action<OrmEntityBuilder<TEntity, GraphEdgeBuilder>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => AddNode(label: null, configure);

    /// <summary>
    /// Declares an entity with the selected node label.
    /// </summary>
    /// <remarks>
    /// A class with a name of its own is stored apart from its base and declares its own key and relationships.
    /// Leave the name out or repeat the name given to the base to store both in one place.
    /// Several classes can share a name. Each concrete class then needs <c>HasDiscriminator</c>.
    /// </remarks>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="label">The node label in the database.</param>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="ArgumentNullException"><paramref name="label"/> is null.</exception>
    /// <exception cref="ArgumentException">The label is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, the node derives from an edge, an inherited property is missing or has a different type, or the model is built.</exception>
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
    /// <exception cref="InvalidOperationException">The class is already declared, a base class is declared late, an end is missing, the edge class has more than two relationships, or the model is built.</exception>
    public GraphEdgeBuilder Edge<TEdge>(Action<GraphEdgeBuilder<TEdge>> configure)
        where TEdge : class, IOrmEntity<TEdge>
    {
        ArgumentNullException.ThrowIfNull(configure);
        GraphEdgeBuilder<TEdge> edge = new(this);
        configure(edge);
        (GraphEdgeBuilder from, GraphEdgeBuilder to) = edge.GetEnds();
        if (TEdge.Navigations is { Count: > 2 } properties)
        {
            string extra = properties.First(name => name != from.Navigation.Name && name != to.Navigation.Name);
            string type = typeof(TEdge).Name;
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExtraEdgeRelationship,
                type, type, extra));
        }

        _edges.Add(from.Navigation.Source, (from.Navigation, to.Navigation));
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
        return key.Count == 0 && _edges.TryGetValue(entity, out var ends) ? [ends.From, ends.To] : key;
    }

    /// <summary>
    /// Builds the database layout from the validated entity declarations.
    /// </summary>
    /// <param name="model">The validated model of classes and relationships.</param>
    /// <returns>The model with graph nodes and edges.</returns>
    /// <exception cref="InvalidOperationException">A node key contains a relationship, an edge has an extra relationship,
    /// two edges with overlapping ends share a name, a node label cannot distinguish its entities, or property names collide.</exception>
    protected override IOrmModel CreateModel(IOrmModel model)
    {
        List<GraphNode> nodes = [];
        foreach (IOrmEntityType entity in model.Entities.Where(entity => !_edges.ContainsKey(entity)))
        {
            if (entity.Key.OfType<IOrmEntityNavigation>().FirstOrDefault() is { } reference)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NodeKeyInvalid, entity.Type.Name, reference.Name));
            }

            nodes.Add(new GraphNode(GetName(entity, name => name), entity, CreateProperties(entity)));
        }

        foreach (var place in nodes.GroupBy(node => node.Label))
        {
            EnsureDiscriminators(place.Key, place.Select(node => node.Entity), StoredName, StringComparer.Ordinal);
        }

        List<GraphEdge> edges = [];
        foreach (IOrmEntityNavigation navigation in model.Relationships)
        {
            if (_edges.ContainsKey(navigation.Target))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExtraEdgeRelationship,
                    navigation.Target.Type.Name, navigation.Source.Type.Name, navigation.Name));
            }

            if (!_edges.TryGetValue(navigation.Source, out var ends))
            {
                edges.Add(new GraphEdge(GetEdgeName(navigation, navigation.Name), navigation.Inverse, navigation, null, []));
            }
            else if (navigation == ends.From)
            {
                IOrmEntityType entity = navigation.Source;
                edges.Add(new GraphEdge(GetEdgeName(navigation, entity.Name), ends.From, ends.To, entity, CreateProperties(entity)));
            }
        }

        foreach (var group in edges.GroupBy(edge => edge.Name))
        {
            List<GraphEdge> previous = [];
            foreach (GraphEdge edge in group)
            {
                if (previous.Find(other => Overlap(other.From.Target, edge.From.Target) && Overlap(other.To.Target, edge.To.Target)) is { } repeated)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EdgeRepeated,
                        Describe(repeated), Describe(edge), edge.Name));
                }

                previous.Add(edge);
            }
        }

        return new GraphModel(model, nodes.AsReadOnly(), edges.AsReadOnly());

        // A derived node is also a node of its base, but siblings never describe the same node.
        static bool Overlap(IOrmEntityType first, IOrmEntityType second) => Includes(first, second) || Includes(second, first);

        static bool Includes(IOrmEntityType parent, IOrmEntityType entity)
            => parent == entity || entity.BaseType is { } ancestor && Includes(parent, ancestor);

        static string Describe(GraphEdge edge) => edge.Entity?.Type.Name ?? $"{edge.To.Source.Type.Name}.{edge.To.Name}";
    }

    private string StoredName(IOrmTypeMember member)
        => GetName(member) ?? JsonNamingPolicy.CamelCase.ConvertName(member.Name.Replace(".", "", StringComparison.Ordinal));

    private IReadOnlyList<GraphProperty> CreateProperties(IOrmEntityType entity)
    {
        IOrmTypeMember? discriminator = GetDiscriminator(entity, out object? value);
        var members = discriminator is null ? entity.Values : entity.Values.Union([discriminator]);
        EnsureUniqueNames(entity, members, StoredName, StringComparer.Ordinal);
        return [.. members.Select(member => new GraphProperty(StoredName(member), member, member == discriminator ? value : null))];
    }

    private string GetEdgeName(IOrmEntityNavigation navigation, string name)
        => GetName(navigation) ?? JsonNamingPolicy.SnakeCaseUpper.ConvertName(name);

    private void AddNode<TEntity>(string? label, Action<OrmEntityBuilder<TEntity, GraphEdgeBuilder>>? configure)
        where TEntity : class, IOrmEntity<TEntity>
    {
        if (_edges.Keys.FirstOrDefault(edge => typeof(TEntity).IsSubclassOf(edge.Type)) is { } parent)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NodeOfEdge,
                typeof(TEntity).Name, parent.Type.Name));
        }

        OrmEntityBuilder<TEntity, GraphEdgeBuilder> node = new(this, label, (navigation, setName) => new GraphEdgeBuilder(navigation, setName));
        configure?.Invoke(node);
    }
}
