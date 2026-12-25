using System;
using System.Collections.Generic;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Is what a part of an expression means in the database.
/// </summary>
internal abstract record QueryNode;

/// <summary>
/// Is a value that is known before the query is sent. It becomes a parameter once the type of the other side is known.
/// </summary>
internal sealed record ConstantNode(object? Value, Type Type) : QueryNode;

/// <summary>
/// Is an entity.
/// </summary>
internal sealed record EntityNode(EntitySource Source) : QueryNode;

/// <summary>
/// Is a value object with several stored values.
/// </summary>
internal sealed record ValueObjectNode(EntitySource Source, string Path) : QueryNode;

/// <summary>
/// Is a collection of related entities.
/// </summary>
/// <param name="Owner">The expression for the entity that has it.</param>
/// <param name="Source">The entity that has it.</param>
/// <param name="Link">The relationship.</param>
internal sealed record CollectionNode(Expression Owner, EntitySource Source, EntityLink Link) : QueryNode
{
    /// <summary>
    /// Gets the parameter for an item, which all filters and the selector share.
    /// </summary>
    public ParameterExpression Item { get; } = Expression.Parameter(Link.Target.Accessor.Type, "item");

    public IReadOnlyList<Expression> Filters { get; init; } = [];

    public Expression? Selector { get; init; }
}

/// <summary>
/// Is one value.
/// </summary>
/// <param name="Write">Writes the value. It can join another entity to have it, so it runs only when the text is used.</param>
/// <param name="Mapping">The conversion of the value.</param>
internal sealed partial record ValueNode(Func<string> Write, ValueMapping Mapping) : QueryNode
{
    public ValueNode(string text, ValueMapping mapping)
        : this(() => text, mapping)
    {
    }

    public string Text => Write();

    public bool CanBeNull { get; init; }

    /// <summary>
    /// Gets whether this is a comparison or a combination of them. C# counts it as false when the database does not know
    /// the result.
    /// </summary>
    public bool IsCondition { get; init; }

    /// <summary>
    /// Gets whether the text needs parentheses next to an operator.
    /// </summary>
    public bool IsOperation { get; init; }

    /// <summary>
    /// Gets whether the text needs parentheses next to <c>AND</c> as well.
    /// </summary>
    public bool IsCombination { get; init; }

    /// <summary>
    /// Gets the value and the list when this is a condition that finds the value in a list, so that a query can start from
    /// the list.
    /// </summary>
    public (string Value, string List)? Search { get; init; }

    public string Operand => IsOperation ? $"({Text})" : Text;

    public string Term => IsCombination ? $"({Text})" : Text;

    /// <summary>
    /// Gets the text to order by. The database must not tell one missing value from another there.
    /// </summary>
    public partial string OrderText { get; }

    /// <summary>
    /// Takes the form that is best next to another value, when the database has this one in several.
    /// </summary>
    /// <param name="other">The other side of a comparison, or <see langword="null"/> for a result of the query.</param>
    /// <returns>The same value.</returns>
    public partial ValueNode Match(QueryNode? other);
}
