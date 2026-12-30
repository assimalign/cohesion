using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm;

/// <summary>
/// Describes one direction of the relationship between an entry and its parent. The key of the parent is the start of the
/// other key, so nothing else is stored for it.
/// </summary>
public sealed class KeyValueOrmNavigation : IOrmEntityNavigation
{
    internal KeyValueOrmNavigation(IOrmEntityNavigation declaration, KeyValueOrmEntityType source, KeyValueOrmEntityType target)
    {
        Declaration = declaration;
        Source = source;
        Target = target;
    }

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmEntityNavigation.Source" />
    public KeyValueOrmEntityType Source { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Target" />
    public KeyValueOrmEntityType Target { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Inverse" />
    public KeyValueOrmNavigation Inverse { get; internal set; } = null!;

    /// <inheritdoc />
    public bool IsCollection => Declaration.IsCollection;

    /// <inheritdoc />
    public bool IsOnDependent => Declaration.IsOnDependent;

    /// <inheritdoc />
    public bool IsRequired => Declaration.IsRequired;

    /// <inheritdoc />
    public bool IsShadow => Declaration.IsShadow;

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
