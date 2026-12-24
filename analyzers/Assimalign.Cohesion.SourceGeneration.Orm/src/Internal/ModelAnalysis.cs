using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;

using static Assimalign.Cohesion.SourceGeneration.Orm.Internal.Symbols;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

internal sealed class ModelAnalysis
{
    private readonly Compilation _compilation;
    private readonly Dictionary<INamedTypeSymbol, Model> _models;
    private readonly Dictionary<string, EntityReference> _entities;

    public ModelAnalysis(Compilation compilation, Dictionary<INamedTypeSymbol, Model> models,
        Dictionary<string, EntityReference> entities)
    {
        _compilation = compilation;
        _models = models;
        _entities = entities;
    }

    public void Prepare(Model model)
    {
        var type = model.Type;
        model.ToModel.IsGenerated = model.Own is null || !model.HasOperator(type, model.Own);
        model.ToEntity.IsGenerated = model.Own is null || !model.HasOperator(model.Own, type);
        var properties = GetProperties(type, (property, hidden) =>
            model.Error ??= $"'{property.ContainingType.Name}.{property.Name}' hides '{hidden.ContainingType.Name}.{hidden.Name}', "
                + "so one object would have two values under one name; remove one of them, or override it");

        foreach (var property in properties)
        {
            var element = Element(property.Type);
            var related = element ?? property.Type;
            var target = related is INamedTypeSymbol named && _models.TryGetValue(named, out var listed) ? listed : null;
            string name = $"{property.ContainingType.Name}.{property.Name}";
            bool supplied = !model.ToModel.IsGenerated && !model.ToEntity.IsGenerated
                && model.Own!.GetMembers(property.Name).OfType<IPropertySymbol>().Any();
            if (HasError(property.Type))
            {
                // Repeating an unresolved type in a generated declaration would duplicate the compiler error.
                if (!supplied && HoldsValue(property))
                {
                    model.Error ??= $"this project cannot see the type of '{name}'; reference its assembly, "
                        + "or move the type to a referenced project when another generator writes it here";
                }

                continue;
            }

            if (!supplied && target is null && _entities.TryGetValue(FullName(related), out var reference)
                && (reference.DerivedModel is null || reference.Entity is null))
            {
                string entity = (reference.Entity ?? reference.DerivedModel)!;
                model.Error ??= $"'{name}' leads to '{related.Name}', which '{entity}' derives from; "
                    + $"declare [OrmEntity(typeof({related.Name}))] partial class {entity} instead, or declare the property and both casts in a partial class";
                continue;
            }

            model.Members.Add(new Model.Member(property, target, target is not null && element is not null)
            {
                CanSet = property.SetMethod is { } setter && Accessible(setter),
                LeadsToModel = target is not null || Arguments(property.Type).Any(ContainsModel)
                    || property.Type.AllInterfaces.SelectMany(Arguments).Any(ContainsModel)
            });
        }

        if (model.IsAbstract && model.Children.Count == 0)
        {
            model.Error ??= type.IsAbstract
                ? $"'{type.Name}' is abstract and no listed model derives from it; list a concrete model that derives from it"
                : $"'{model.Name}' is abstract and no listed model derives from '{type.Name}'; remove abstract, or list a model that derives from it";
        }

        if (model.ToModel.IsGenerated && !model.IsAbstract)
        {
            ChooseConstructor(model);
        }

        foreach (var item in model.Members)
        {
            item.Kept = item.CanSet || item.Parameter is not null
                || (!model.ToModel.IsGenerated || model.IsAbstract || model.Error is not null) && HoldsValue(item.Property);
        }

        bool ContainsModel(ITypeSymbol type) => type is INamedTypeSymbol named && _models.ContainsKey(named) || Arguments(type).Any(ContainsModel);
    }

    private void ChooseConstructor(Model model)
    {
        var chosen = model.Type.InstanceConstructors.Where(ctor => Accessible(ctor) && !IsForbidden(ctor))
            .Where(constructor => constructor.Parameters.All(parameter => parameter.IsOptional || Match(parameter) is not null))
            .OrderByDescending(constructor => constructor.Parameters.Count(parameter => Match(parameter) is { CanSet: false }))
            .ThenBy(static constructor => constructor.Parameters.Length)
            .FirstOrDefault();
        if (chosen is null)
        {
            model.Error ??= $"'{model.Type.Name}' has no constructor that this project can call with its properties; "
                + "give it one, or write the cast to the model in a partial class";
            return;
        }

        foreach (var parameter in chosen.Parameters)
        {
            if (Match(parameter) is { } item)
            {
                item.Parameter = parameter;
            }
        }

        model.SetsRequired = SetsRequired(chosen);
        if (!model.SetsRequired && Required(model.Type).FirstOrDefault(member =>
            member is IFieldSymbol || !model.Members.Any(item => item.Name == member.Name)) is { } missing)
        {
            model.Error ??= $"'{missing.ContainingType.Name}.{missing.Name}' is required and is not a public property with a getter; "
                + "make it one, or write the cast to the model in a partial class";
        }

        Model.Member? Match(IParameterSymbol parameter) => model.Members.Find(item => Matches(parameter, item.Property));
    }

    public void PlanDeclarations(Model model)
    {
        var written = model.Parents().Prepend(model).SelectMany(static ancestor => Hierarchy(ancestor.Own))
            .SelectMany(static type => type.GetMembers())
            .Where(member => Same(member.ContainingType, model.Own) || member.DeclaredAccessibility != Accessibility.Private)
            .ToLookup(static member => member.Name);
        var inherited = new HashSet<string>(model.Base?.Members.Where(static item => item.Kept).Select(static item => item.Name) ?? []);
        foreach (var item in model.Members)
        {
            var own = written[item.Name].FirstOrDefault();
            string name = $"{item.Property.ContainingType.Name}.{item.Name}";
            if (!item.Kept && item.Target is not null && IsAutomatic(item.Property) && own is null)
            {
                // Keep the property available to callers even when the model cannot take it back.
                model.Error ??= $"'{name}' leads to '{item.Target.Name}' and cannot be set; "
                    + "give it set or init, or write the cast to the model in a partial class";
                item.Kept = true;
            }

            item.Declare = item.Kept && own is null && !inherited.Contains(item.Name);
            if (item.Declare && item.Name == model.Name)
            {
                model.Error ??= $"'{name}' has the name of its entity; {ModelReader.ChooseEntityName(model.Type)}";
                item.Declare = false;
            }

            if (item.Kept && own is not null and not IPropertySymbol { IsStatic: false })
            {
                model.Error ??= $"'{own.ContainingType.Name}.{item.Name}' is not a property that can hold '{name}'; give it another name";
            }
        }
    }

    public void Resolve(Model model, Compilation compilation)
    {
        if (model.Base is { } parent && !Same(model.Entity.BaseType, parent.Entity))
        {
            model.Error ??= parent.Own?.IsSealed == true
                ? $"'{model.Name}' has to derive from '{parent.Name}', which is sealed; remove sealed from '{parent.Name}'"
                : $"'{model.Name}' has another base class; let it derive from '{parent.Name}'";
        }

        // Symbols of source types belong to the augmented compilation when checking user-defined conversions.
        var type = model.Type.DeclaringSyntaxReferences.FirstOrDefault() is { } syntax && _compilation.ContainsSyntaxTree(syntax.SyntaxTree)
            ? compilation.GetSemanticModel(syntax.SyntaxTree).GetDeclaredSymbol(syntax.GetSyntax()) as INamedTypeSymbol : model.Type;
        var properties = GetProperties(type ?? model.Type).ToDictionary(static property => property.Name);
        var entityProperties = Hierarchy(model.Entity).SelectMany(static t => t.GetMembers().OfType<IPropertySymbol>())
            .Where(static property => !property.IsStatic && !property.IsIndexer)
            .ToLookup(static property => property.Name);
        foreach (var item in model.Members)
        {
            if (item.Declare && item.Target is { Entity.ContainingType: not null } target && !ModelGraph.CanExpose(compilation, model, target))
            {
                item.Kept = item.Declare = false;
                model.Error ??= $"'{item.Property.ContainingType.Name}.{item.Name}' leads to '{target.Name}', "
                    + $"which can only be seen inside '{target.Entity.ContainingType.Name}'; make '{target.Name}' internal";
                continue;
            }

            var own = entityProperties[item.Name].FirstOrDefault();
            if (own is null || !properties.TryGetValue(item.Name, out var original))
            {
                continue;
            }

            item.OnEntity = own;
            item.Original = original;
            item.EntitySetter = Accessor(own, static property => property.SetMethod);
            item.CanSetEntity = item.EntitySetter is { } setter && compilation.IsSymbolAccessibleWithin(setter, model.Entity);
            if (HasError(own.Type))
            {
                // Invalid accessibility on a top-level entity already has a compiler error.
                if (item.Declare)
                {
                    item.Declare = false;
                    model.Invalid = true;
                }

                continue;
            }

            if (item.Declare)
            {
                continue;
            }

            var expected = item.Target?.Entity ?? original.Type;
            var actual = item.IsList ? Element(own.Type) : own.Type;
            if (item.Target is not null && actual is not null && Same(actual, item.IsList ? Element(original.Type) : original.Type))
            {
                // The entity reader can point to the offending property and suggest its entity type.
                continue;
            }

            if (model.ToModel.IsGenerated && item.Kept && (Accessor(own, static property => property.GetMethod) is not { } getter
                || !compilation.IsSymbolAccessibleWithin(getter, model.Entity)))
            {
                model.Error ??= $"the cast to the model cannot read '{own.ContainingType.Name}.{item.Name}'; "
                    + "give it a getter, or write the cast to the model in a partial class";
            }
            else if (model.ToModel.IsGenerated && item.Kept && (actual is null || !compilation.ClassifyCommonConversion(actual, expected).IsImplicit)
                || model.ToEntity.IsGenerated && item.CanSetEntity && (actual is null || !compilation.ClassifyCommonConversion(expected, actual).IsImplicit))
            {
                model.Error ??= $"'{own.ContainingType.Name}.{item.Name}' is '{own.Type.ToDisplayString()}' and "
                    + $"'{original.ContainingType.Name}.{item.Name}' is '{original.Type.ToDisplayString()}'; "
                    + "give them implicit conversions or write the casts in a partial class";
            }
        }

        if (!model.ToEntity.IsGenerated || model.IsAbstract)
        {
            return;
        }

        var constructor = model.Entity.InstanceConstructors.FirstOrDefault(static ctor => ctor.Parameters.IsEmpty);
        if (constructor is null)
        {
            model.Error ??= $"'{model.Name}' has no constructor without parameters; give it one, or write the cast to the entity in a partial class";
        }
        else if (!SetsRequired(constructor) && Required(model.Entity).FirstOrDefault(required =>
            required is IFieldSymbol || !model.Members.Any(item => item.Name == required.Name && item.CanSetEntity)) is { } missing)
        {
            model.Error ??= $"'{missing.ContainingType.Name}.{missing.Name}' is required and the model cannot supply it; "
                + "write the cast to the entity in a partial class";
        }
    }

    public static void CheckCycles(Model model)
    {
        foreach (var item in model.Members)
        {
            if (item.Kept && model.ToModel.LeadsBack(item.Target?.ToModel))
            {
                if (!item.CanSet || item.Property.SetMethod!.IsInitOnly)
                {
                    Refuse(item.Property);
                }
                else if (!item.IsList && item.Parameter is { IsOptional: false, NullableAnnotation: NullableAnnotation.NotAnnotated })
                {
                    Refuse(item.Property, ", but the constructor needs it first; let it accept null");
                }
            }

            if (item.CanSetEntity && item.EntitySetter!.IsInitOnly && model.ToEntity.LeadsBack(item.Target?.ToEntity))
            {
                Refuse(item.OnEntity!);
            }
        }

        void Refuse(IPropertySymbol property, string advice = " and cannot be set after it is created; give it set")
            => model.Error ??= $"'{property.ContainingType.Name}.{property.Name}' can lead back to the same object{advice}, "
                + "or write the cast in a partial class without following it back to the same object";
    }

    private static bool IsForbidden(IMethodSymbol constructor) => constructor.GetAttributes().Any(static mark =>
        mark.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute"
        && mark.ConstructorArguments.Length == 2 && mark.ConstructorArguments[1].Value is true);

    private static bool SetsRequired(IMethodSymbol constructor)
        => constructor.GetAttributes().Any(static mark =>
            mark.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");

    private static IEnumerable<ISymbol> Required(INamedTypeSymbol type)
        => Hierarchy(type).SelectMany(static current => current.GetMembers())
            .Where(static member => member is IFieldSymbol { IsRequired: true } or IPropertySymbol { IsRequired: true });

    private bool Accessible(ISymbol symbol) => _compilation.IsSymbolAccessibleWithin(symbol, _compilation.Assembly);
}
