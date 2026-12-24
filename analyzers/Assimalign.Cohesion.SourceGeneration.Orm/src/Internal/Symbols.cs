using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

internal static class Symbols
{
    public static bool Same(ISymbol? first, ISymbol? second) => SymbolEqualityComparer.Default.Equals(first, second);

    public static bool IsEntityAttribute(AttributeData attribute)
        => attribute.AttributeClass?.ToDisplayString() == EntityReader.AttributeName;

    public static string Identifier(string name) => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;

    public static string FullName(ITypeSymbol type)
        => type.TypeKind == TypeKind.Dynamic ? "object" : type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    public static ITypeSymbol Unwrap(ITypeSymbol type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : type;

    public static bool AllowsNull(ITypeSymbol type)
        => type.NullableAnnotation == NullableAnnotation.Annotated || !Same(type, Unwrap(type));

    public static bool CanBeNull(ITypeSymbol type) => !type.IsValueType || !Same(type, Unwrap(type));

    /// <summary>
    /// Checks for missing nullable annotations, including those on type arguments of a struct.
    /// </summary>
    /// <param name="type">The property type as declared by the model.</param>
    /// <returns>Whether writing the type under nullable annotations would change its meaning.</returns>
    public static bool IsOblivious(ITypeSymbol type)
        => !type.IsValueType && type.NullableAnnotation == NullableAnnotation.None || Arguments(type).Any(IsOblivious);

    public static bool InSystem(ITypeSymbol type)
        => type.ContainingNamespace?.ToDisplayString() is string ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal));

    public static bool IsFrameworkType(ITypeSymbol type)
        => InSystem(type) && type.ContainingAssembly?.Name is string name
            && (name is "System" or "mscorlib" or "netstandard" || name.StartsWith("System.", StringComparison.Ordinal));

    public static bool Matches(IParameterSymbol parameter, IPropertySymbol property)
        => parameter.RefKind is RefKind.None or RefKind.In or RefKind.RefReadOnlyParameter
            && string.Equals(parameter.Name, property.Name, StringComparison.OrdinalIgnoreCase)
            && (Same(parameter.Type, property.Type) || property.Type.AllInterfaces.Contains(parameter.Type, SymbolEqualityComparer.Default));

    public static bool HoldsValue(IPropertySymbol property) => property.SetMethod is not null || IsAutomatic(property);

    public static bool IsAutomatic(IPropertySymbol property)
        => property.DeclaringSyntaxReferences.Length > 0
            ? property.ContainingType.GetMembers().OfType<IFieldSymbol>()
                .Any(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property))
            : property.GetMethod?.GetAttributes().Any(static attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CompilerGeneratedAttribute") == true;

    public static bool HasError(ITypeSymbol type)
        => type.TypeKind == TypeKind.Error
            || type is IArrayTypeSymbol array && HasError(array.ElementType)
            || type is INamedTypeSymbol named && (named.TypeArguments.Any(HasError) || named.ContainingType is { } outer && HasError(outer));

    public static IEnumerable<INamedTypeSymbol> Hierarchy(INamedTypeSymbol? type)
    {
        for (var current = type; current is { SpecialType: SpecialType.None, TypeKind: not TypeKind.Error }; current = current.BaseType)
        {
            yield return current;
        }
    }

    public static List<IPropertySymbol> GetProperties(ITypeSymbol type, Action<IPropertySymbol, IPropertySymbol>? onHiding = null)
    {
        var hierarchy = new Stack<ITypeSymbol>();
        for (ITypeSymbol? current = type; current is { SpecialType: SpecialType.None }; current = current.BaseType)
        {
            hierarchy.Push(current);
        }

        if (type.TypeKind == TypeKind.Interface)
        {
            foreach (var inherited in type.AllInterfaces)
            {
                hierarchy.Push(inherited);
            }
        }

        var positions = new Dictionary<string, int>();
        var properties = new List<IPropertySymbol>();
        foreach (var declaring in hierarchy)
        {
            foreach (var property in declaring.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                // An override or a hiding property occupies the original declaration's position.
                if (!positions.TryGetValue(property.Name, out int index))
                {
                    positions.Add(property.Name, properties.Count);
                    properties.Add(property);
                }
                // A partial override inherits the other accessor from the base property.
                else if (!property.IsOverride
                    || ((property.GetMethod is null) == (properties[index].GetMethod is null)
                        && (property.SetMethod is null) == (properties[index].SetMethod is null)))
                {
                    if (onHiding is not null && !property.IsOverride && !Same(declaring, properties[index].ContainingType)
                        && HoldsValue(properties[index]))
                    {
                        onHiding(property, properties[index]);
                    }

                    properties[index] = property;
                }
            }
        }

        properties.RemoveAll(static property => property.GetMethod?.DeclaredAccessibility != Accessibility.Public);
        return properties;
    }

    public static bool IsPublic(INamedTypeSymbol type)
        => type.DeclaredAccessibility == Accessibility.Public && (type.ContainingType is null || IsPublic(type.ContainingType));

    public static bool IsObsolete(ISymbol symbol)
        => symbol.GetAttributes().Any(static mark => mark.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute")
            || symbol.ContainingType is { } owner && IsObsolete(owner);

    public static bool IsForbidden(IMethodSymbol constructor) => constructor.GetAttributes().Any(static mark =>
        mark.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute"
        && mark.ConstructorArguments.Length == 2 && mark.ConstructorArguments[1].Value is true);

    public static bool SetsRequired(IMethodSymbol constructor)
        => constructor.GetAttributes().Any(static mark =>
            mark.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");

    public static IEnumerable<ISymbol> Required(INamedTypeSymbol type)
        => Hierarchy(type).SelectMany(static current => current.GetMembers())
            .Where(static member => member is IFieldSymbol { IsRequired: true } or IPropertySymbol { IsRequired: true });

    // An override can supply only one of the two accessors.
    public static IMethodSymbol? Accessor(IPropertySymbol property, Func<IPropertySymbol, IMethodSymbol?> select)
        => select(property) ?? (property.OverriddenProperty is { } inherited ? Accessor(inherited, select) : null);

    public static bool IsSingleValue(ITypeSymbol type)
        => type.TypeKind is TypeKind.Enum or TypeKind.Dynamic or TypeKind.Array
            || InSystem(type)
            || type.AllInterfaces.Any(static i => i.SpecialType == SpecialType.System_Collections_IEnumerable);

    public static IEnumerable<ITypeSymbol> Arguments(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => [array.ElementType],
        INamedTypeSymbol { ContainingType: { IsGenericType: true } outer } named => Arguments(outer).Concat(named.TypeArguments),
        INamedTypeSymbol named => named.TypeArguments,
        _ => []
    };

    public static ITypeSymbol? Element(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol { Rank: 1 } array)
        {
            return array.ElementType;
        }

        // Copying a stack with a collection expression reverses its order.
        if (Unwrap(type) is not INamedTypeSymbol { Arity: 1 } list || !IsFrameworkType(list)
            || list.Name is "ImmutableStack" or "IImmutableStack")
        {
            return null;
        }

        // Only collection shapes that a collection expression can construct work in both directions.
        if (list.GetAttributes().Any(static attribute => attribute.AttributeClass?.Name == "CollectionBuilderAttribute"))
        {
            return list.TypeArguments[0];
        }

        bool constructible = list.TypeKind == TypeKind.Interface
            ? list.Name is "IList" or "ICollection" or "IReadOnlyList" or "IReadOnlyCollection" or "IEnumerable"
            : !list.IsAbstract && list.InstanceConstructors.Any(static ctor => ctor.DeclaredAccessibility == Accessibility.Public && ctor.Parameters.IsEmpty)
                && Hierarchy(list).Any(static t => t.GetMembers("Add").Any(static member =>
                    member is IMethodSymbol { IsStatic: false, DeclaredAccessibility: Accessibility.Public, Parameters.Length: 1 }));
        return constructible ? list.TypeArguments[0] : null;
    }
}
