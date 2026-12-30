using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Describes one direction of a relationship and the edge that it follows.
/// </summary>
public sealed class GraphOrmNavigation : IOrmEntityNavigation
{
    internal GraphOrmNavigation(IOrmEntityNavigation declaration, GraphOrmEntityType source, GraphOrmEntityType target)
    {
        Declaration = declaration;
        Source = source;
        Target = target;
    }

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmEntityNavigation.Source" />
    public GraphOrmEntityType Source { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Target" />
    public GraphOrmEntityType Target { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Inverse" />
    public GraphOrmNavigation Inverse { get; internal set; } = null!;

    /// <inheritdoc />
    public bool IsCollection => Declaration.IsCollection;

    /// <inheritdoc />
    public bool IsOnDependent => Declaration.IsOnDependent;

    /// <inheritdoc />
    public bool IsRequired => Declaration.IsRequired;

    /// <inheritdoc />
    public bool IsShadow => Declaration.IsShadow;

    /// <summary>
    /// Gets the edge between the two nodes. Both directions have the same one. When one of the two entities is an edge, it is
    /// that edge.
    /// </summary>
    public GraphOrmEdge Edge { get; internal set; } = null!;

    IOrmType IOrmTypeMember.Type => Target;

    IOrmEntityType IOrmEntityNavigation.Source => Source;

    IOrmEntityType IOrmEntityNavigation.Target => Target;

    IOrmEntityNavigation IOrmEntityNavigation.Inverse => Inverse;

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntityNavigation Declaration { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Source}.{Name}";
}
