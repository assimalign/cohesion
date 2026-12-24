using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;

using static Assimalign.Cohesion.SourceGeneration.Orm.Internal.Symbols;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

internal static class ModelGraph
{
    // A derived conversion may lead back to its base. Handwritten conversions cannot pass on a dictionary.
    public static void FindCycles(List<Model> models, bool toModel)
    {
        var indices = new Dictionary<Model, int>();
        var stack = new Stack<Model>();
        foreach (var model in models.Where(model => !indices.ContainsKey(model)))
        {
            Visit(model);
        }

        int Visit(Model model)
        {
            int index = indices.Count;
            indices.Add(model, index);
            stack.Push(model);
            int lowest = index;
            bool self = false;
            bool tracks = false;
            foreach (var next in Next(model))
            {
                lowest = Math.Min(lowest, indices.TryGetValue(next, out int known) ? known : Visit(next));
                self |= next == model;
                tracks |= next.GetCast(toModel).Tracks;
            }

            if (lowest == index)
            {
                var cycle = self || stack.Peek() != model ? model.GetCast(toModel) : null;
                Model member;
                do
                {
                    member = stack.Pop();
                    var cast = member.GetCast(toModel);
                    cast.Cycle = cycle;
                    cast.Tracks = tracks || cycle is not null;
                    // A completed component can be reached but cannot lead back to the caller.
                    indices[member] = int.MaxValue;
                }
                while (member != model);
            }

            return lowest;
        }

        IEnumerable<Model> Next(Model model) => !model.GetCast(toModel).IsGenerated ? [] : model.Children.Concat(
            model.Members.Where(item => toModel ? item.Kept : item.CanSetEntity).Select(static item => item.Target).OfType<Model>());
    }

    public static void AddInverses(List<Model> models, Compilation compilation)
    {
        foreach (var source in models)
        {
            var lists = source.Members.Where(item => item.Kept && item.IsList
                && source.Base?.Members.Any(inherited => inherited.Name == item.Name) != true).ToList();
            var counts = lists.SelectMany(static item => item.Target!.Parents().Prepend(item.Target)).ToLookup(static target => target);
            foreach (var list in lists)
            {
                var target = list.Target!;
                if (source != target && counts[target].Count() == 1 && CanExpose(compilation, target, source) && !HasInverse(target, source))
                {
                    target.Inverses.Add((source, list.Name));
                }
            }
        }
    }

    // A nonpublic type makes every entity that exposes it nonpublic in turn.
    public static void SetAccessibility(List<Model> models)
    {
        var entities = models.ToDictionary(static model => (ISymbol)model.Entity, SymbolEqualityComparer.Default);

        // The bound class includes the application's part, but inverses have yet to be bound.
        var signatures = models.ToDictionary(static model => model, static model => model.Entity.GetMembers()
            .Where(static member => member.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal)
            .SelectMany(Signature).Append(model.Entity.BaseType!).SelectMany(ExposedTypes).ToList());
        var users = models.SelectMany(model => model.Inverses.Select(static inverse => inverse.Source)
            .Concat(signatures[model].Where(entities.ContainsKey).Select(type => entities[type]))
            .Select(other => (other, model))).ToLookup(static pair => pair.other, static pair => pair.model);
        var queue = new Queue<Model>();
        foreach (var model in models)
        {
            model.IsPublic = IsPublic(model.Type)
                && signatures[model].All(type => type.TypeKind == TypeKind.Error || entities.ContainsKey(type) || IsPublic(type))
                && (!model.HasAccessibility || model.Own!.DeclaredAccessibility == Accessibility.Public)
                && (model.Own?.ContainingType is not { } outer || IsPublic(outer));
            if (!model.IsPublic)
            {
                queue.Enqueue(model);
            }
        }

        while (queue.Count > 0)
        {
            foreach (var user in users[queue.Dequeue()])
            {
                if (user.IsPublic)
                {
                    user.IsPublic = false;
                    queue.Enqueue(user);
                }
            }
        }

        // Property and event accessors expose their types through method signatures too.
        static IEnumerable<ITypeSymbol> Signature(ISymbol member) => member switch
        {
            IFieldSymbol field => [field.Type],
            IMethodSymbol method => method.Parameters.Select(static parameter => parameter.Type).Append(method.ReturnType),
            _ => []
        };

        static IEnumerable<INamedTypeSymbol> ExposedTypes(ITypeSymbol type)
        {
            var arguments = Arguments(type).SelectMany(ExposedTypes);
            return type is INamedTypeSymbol named ? arguments.Prepend(named) : arguments;
        }
    }

    public static bool CanExpose(Compilation compilation, Model owner, Model target)
    {
        // A public property must be visible to the callers of its class, even when both types share an enclosing class.
        for (var type = owner.Entity; type.ContainingType is { } outer; type = outer)
        {
            if (type.DeclaredAccessibility == Accessibility.Private)
            {
                return compilation.IsSymbolAccessibleWithin(target.Entity, outer);
            }
        }

        return compilation.IsSymbolAccessibleWithin(target.Entity, compilation.Assembly);
    }

    private static bool HasInverse(Model target, Model source)
    {
        string name = source.Type.Name;
        return target.Name == name || target.Members.Any(member => member.Target == source)
            || Hierarchy(target.Type).Concat(Hierarchy(target.Entity)).SelectMany(static type => type.GetMembers())
                .Any(member => member.Name == name || member is IPropertySymbol property && Same(Element(property.Type) ?? property.Type, source.Entity))
            || target.Parents().Prepend(target).Any(HasName)
            || target.Children.Any(UsesName);

        bool HasName(Model model) => model.Inverses.Any(inverse => inverse.Source.Type.Name == name);

        // An inverse on the base must not hide a property or inverse of a descendant.
        bool UsesName(Model child) => child.Type.GetMembers(name).Length > 0 || child.Entity.GetMembers(name).Length > 0
            || HasName(child) || child.Children.Any(UsesName);
    }
}
