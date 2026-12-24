using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;

using static Assimalign.Cohesion.SourceGeneration.Orm.Internal.Symbols;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

internal sealed class ValueCasts
{
    public const string Empty = "has no property that can be read and set again; give its properties init setters, "
        + "or give it casts to and from the type to store, such as string; what another generator writes in this project cannot be seen here";
    private const string abstractValue = "is abstract, so its values cannot be restored; make it an entity, "
        + "or give it casts to and from the type to store, such as string";
    private const string interfaceValue = "is an interface, so its values cannot be restored; declare the property as a class or struct";

    private readonly Dictionary<ITypeSymbol, Value> _values = new(SymbolEqualityComparer.IncludeNullability);

    // The search for relationships and the row reader must stop at the same storage boundary.
    public Value Read(ITypeSymbol type)
    {
        if (!_values.TryGetValue(type, out var value))
        {
            value = Find(type);
            _values.Add(type, value);
        }

        return value;
    }

    private static Value Find(ITypeSymbol type)
    {
        bool single = IsSingleValue(type);
        var properties = single ? [] : GetProperties(type);
        string? unavailable = type.TypeKind == TypeKind.Interface ? interfaceValue : type.IsAbstract ? abstractValue : null;
        Value ordinary = single ? new(type) : new(Members: properties, Reason: unavailable);
        if (type is not INamedTypeSymbol named || type.TypeKind == TypeKind.Enum || IsFrameworkType(type))
        {
            return ordinary;
        }

        // A conversion declared by the base creates a base instance, so only the outward cast can be inherited.
        var from = Operators(named).Where(method => Same(Unwrap(method.ReturnType), named) && CanStore(StorageType(method.Parameters[0].Type)))
            .ToList();
        var to = Hierarchy(named).SelectMany(Operators)
            .Where(method => Same(Unwrap(method.Parameters[0].Type), method.ContainingType) && CanStore(Unwrap(method.ReturnType)))
            .ToList();
        var choices = to.Select(static method => StorageType(method.ReturnType))
            .Intersect<ITypeSymbol>(from.Select(static method => StorageType(method.Parameters[0].Type)), SymbolEqualityComparer.Default).ToList();

        // Types added to System by an application retain the framework convention unless the casts are unambiguous.
        if (InSystem(named) && choices.Count != 1)
        {
            return ordinary;
        }

        if (choices.Count == 0)
        {
            if (to.Count == 0 && from.Count == 0)
            {
                return ordinary;
            }

            bool outward = to.Count > 0;
            var stored = outward ? Unwrap(to[0].ReturnType) : StorageType(from[0].Parameters[0].Type);
            string reason = $"can be cast {(outward ? "to" : "from")} {stored.ToDisplayString()} but not {(outward ? "from" : "to")} it; "
                + $"declare the other cast in '{named.Name}' as well";
            return ordinary with { Reason = reason };
        }

        if (!single && CanRestore(named, properties))
        {
            return ordinary;
        }

        var automatic = properties.Where(IsAutomatic).ToList();
        var chosen = choices.Count == 1 ? choices[0] : automatic.Count == 1
            ? choices.Find(stored => Same(stored, StorageType(automatic[0].Type))) : null;
        if (chosen is null)
        {
            string names = string.Join(" and ", choices.Select(static choice => choice.ToDisplayString()));
            return new Value(Reason: $"can be cast to and from {names}; keep the casts of one of them, "
                + $"give '{named.Name}' a single automatic property of the type to store, or declare the property as one of them");
        }

        // Passing null through a conversion says nothing about a value that is present.
        var cast = to.First(method => Same(chosen, StorageType(method.ReturnType)));
        return new Value(chosen, !AllowsNull(cast.ReturnType) || AllowsNull(cast.Parameters[0].Type),
            To: cast, From: from.First(method => Same(chosen, StorageType(method.Parameters[0].Type))));
    }

    private static bool CanRestore(INamedTypeSymbol type, List<IPropertySymbol> properties)
    {
        if (type.IsAbstract || properties.Count == 0)
        {
            return false;
        }

        // A constructor parameter can reveal the value behind a computed getter even across assemblies.
        var constructors = type.InstanceConstructors.Where(static ctor => ctor.DeclaredAccessibility == Accessibility.Public).ToList();
        var held = properties.Where(property => HoldsValue(property) || constructors.Any(ctor => Takes(ctor, property))).ToList();

        // Metadata exposes private fields for struct layout. A parameterless constructor cannot restore hidden state.
        bool hidden = type.IsValueType && type.GetMembers().OfType<IFieldSymbol>().Count(static field => !field.IsStatic) > held.Count;
        return held.Count > 0 && constructors.Any(ctor =>
            (!hidden || held.Any(property => Takes(ctor, property)))
            && ctor.Parameters.All(parameter => parameter.IsOptional || held.Any(property => Matches(parameter, property)))
            && held.All(property => property.SetMethod?.DeclaredAccessibility == Accessibility.Public || Takes(ctor, property)));

        static bool Takes(IMethodSymbol ctor, IPropertySymbol property) => ctor.Parameters.Any(parameter => Matches(parameter, property));
    }

    private static IEnumerable<IMethodSymbol> Operators(INamedTypeSymbol type)
        => type.GetMembers().OfType<IMethodSymbol>().Where(static method => method is { MethodKind: MethodKind.Conversion, Parameters.Length: 1 });

    // Tuple element names can differ on the two declarations of the same storage type.
    private static ITypeSymbol StorageType(ITypeSymbol type)
        => Unwrap(type) is INamedTypeSymbol { TupleUnderlyingType: { } tuple } ? tuple : Unwrap(type);

    private static bool CanStore(ITypeSymbol type)
        => !type.IsRefLikeType && (type.TypeKind is TypeKind.Enum or TypeKind.Array || IsFrameworkType(type)
            || InSystem(type) && type is INamedTypeSymbol named && !Operators(named).Any(method => Same(Unwrap(method.ReturnType), type)));

    internal sealed record Value(ITypeSymbol? Stored = null, bool Required = true, List<IPropertySymbol>? Members = null, string? Reason = null,
        IMethodSymbol? To = null, IMethodSymbol? From = null);
}
