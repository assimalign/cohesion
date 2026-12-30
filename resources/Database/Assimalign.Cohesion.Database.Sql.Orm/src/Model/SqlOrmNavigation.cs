using System;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Describes one direction of a relationship and what connects the rows.
/// </summary>
public sealed class SqlOrmNavigation : IOrmEntityNavigation
{
    internal SqlOrmNavigation(IOrmEntityNavigation declaration, SqlOrmEntity source, SqlOrmEntity target)
    {
        Declaration = declaration;
        Source = source;
        Target = target;
    }

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmEntityNavigation.Source" />
    public SqlOrmEntity Source { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Target" />
    public SqlOrmEntity Target { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Inverse" />
    public SqlOrmNavigation Inverse { get; internal set; } = null!;

    /// <inheritdoc />
    public bool IsCollection => Declaration.IsCollection;

    /// <inheritdoc />
    public bool IsOnDependent => Declaration.IsOnDependent;

    /// <inheritdoc />
    public bool IsRequired => Declaration.IsRequired;

    /// <inheritdoc />
    public bool IsShadow => Declaration.IsShadow;

    /// <summary>
    /// Gets the foreign key of the relationship, or <see langword="null"/> when a join table connects the rows. Both
    /// directions have the same one.
    /// </summary>
    public SqlOrmForeignKey? ForeignKey { get; internal set; }

    /// <summary>
    /// Gets the join table of a many-to-many relationship, or <see langword="null"/> when a foreign key connects the rows.
    /// </summary>
    public SqlOrmTable? JoinTable { get; internal set; }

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
