using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

/// <summary>
/// Describes how a value is taken apart into its stored values, and how it is put together again.
/// </summary>
/// <param name="Type">The type of the value without <c>Nullable&lt;T&gt;</c>.</param>
/// <param name="Stored">The stored type of a single value, or null for a value object with several.</param>
internal sealed record Shape(ITypeSymbol Type, ITypeSymbol? Stored)
{
    // A cast, or a wrapper around a property that can be null, can have no stored value for a value that is there.
    public bool IsRequired { get; init; } = true;

    public IMethodSymbol? To { get; init; }

    public IMethodSymbol? From { get; init; }

    // The declared type of the elements, which can be Nullable<T>.
    public ITypeSymbol? Element { get; init; }

    // What the casts lead to, or what a collection holds.
    public Shape? Inner { get; init; }

    public IReadOnlyList<Part> Parts { get; init; } = [];

    public IMethodSymbol? Constructor { get; init; }

    public bool IsPlain => To is null && Element is null && Parts.Count == 0;

    public int Count => Stored is null ? Parts.Sum(static part => part.Shape.Count) : 1;
}

/// <summary>
/// Describes a property that holds a stored value or a value object.
/// </summary>
internal sealed record Part(IPropertySymbol Property, bool IsRequired, Shape Shape);
