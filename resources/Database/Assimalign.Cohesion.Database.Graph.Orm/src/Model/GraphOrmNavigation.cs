using System;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm;

/// <summary>
/// Describes one direction of a relationship and the edge that it follows.
/// </summary>
public sealed class GraphOrmNavigation : IOrmEntityNavigation
{
    internal GraphOrmNavigation(IOrmEntityNavigation declaration, GraphOrmEntity source, GraphOrmEntity target)
    {
        Declaration = declaration;
        Source = source;
        Target = target;
    }

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmEntityNavigation.Source" />
    public GraphOrmEntity Source { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Target" />
    public GraphOrmEntity Target { get; }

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

    Type IOrmEntityMember.Type => Target.Type;

    Type? IOrmEntityMember.StoredType => null;

    IOrmEntity IOrmEntityNavigation.Source => Source;

    IOrmEntity IOrmEntityNavigation.Target => Target;

    IOrmEntityNavigation IOrmEntityNavigation.Inverse => Inverse;

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntityNavigation Declaration { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Source}.{Name}";
}
