using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using static Assimalign.Cohesion.SourceGeneration.Orm.Internal.Symbols;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

/// <summary>
/// Reads the relationships and restorable values of a single entity while its symbols are available.
/// </summary>
internal sealed class EntityReader
{
    private const int maxDepth = 8;
    internal const string AttributeName = "Assimalign.Cohesion.Orm.OrmEntityAttribute";

    private static readonly DiagnosticDescriptor _missingPartial = new(
        "COHORM0001", "Entity declarations must be partial",
        "'{0}' has to be partial, so that the build can describe the entity '{1}'",
        "Orm", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _invalidEntity = new(
        "COHORM0002", "Unsupported entity declaration",
        "'{0}' cannot be an entity, because it is {1}",
        "Orm", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _entityAsValue = new(
        "COHORM0003", "An entity or recursive value needs a relationship",
        "'{0}.{1}' cannot be stored as a value, because {2}; {3}",
        "Orm", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _emptyValue = new(
        "COHORM0004", "Value object cannot be stored and restored",
        "'{0}.{1}' cannot be stored, because '{2}' {3}",
        "Orm", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _missingSetter = new(
        "COHORM0005", "Automatic property cannot be restored",
        "'{0}.{1}' is not stored, because '{2}' has no setter for it that this project can see; "
            + "give it an init setter, or give '{3}' a constructor parameter named after it",
        "Orm", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _missingNavigationSetter = new(
        "COHORM0006", "Relationship has no setter",
        "'{0}.{1}' leads to an entity but has no setter that this project can see, so a query cannot fill it; declare it as '{2} {1} {{ get; set; }}'",
        "Orm", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _unseenType = new(
        "COHORM0007", "Type of a property is not visible to the build",
        "'{0}.{1}' is left out, because this project cannot see its type; "
            + "list its model when it is an entity to generate, reference its assembly, "
            + "or move the type to a referenced project when another generator writes it here",
        "Orm", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _hiding = new(
        "COHORM0010", "Property of an entity hides another",
        "'{0}.{1}' hides '{2}.{1}', so one object would have two values under one name; {3}",
        "Orm", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private readonly INamedTypeSymbol _entity;
    private readonly TypeDeclarationSyntax _declaration;
    private readonly IReadOnlyDictionary<string, EntityReference> _entities;
    private readonly Model? _model;
    private readonly CancellationToken _cancellationToken;
    private readonly List<DiagnosticInfo> _diagnostics = [];
    private readonly List<string> _navigations = [];
    private readonly List<Property> _properties = [];
    private readonly ValueCasts _values = new();
    private bool _inherited;

    public EntityReader(INamedTypeSymbol entity, TypeDeclarationSyntax declaration,
        IReadOnlyDictionary<string, EntityReference> entities, Model? model, CancellationToken cancellationToken)
    {
        _entity = entity;
        _declaration = declaration;
        _entities = entities;
        _model = model;
        _cancellationToken = cancellationToken;
    }

    public IReadOnlyList<DiagnosticInfo> Diagnostics => _diagnostics;

    public bool Validate()
    {
        if (_declaration.Ancestors().OfType<ExtensionBlockDeclarationSyntax>().Any())
        {
            return false;
        }

        string? reason = _entity switch
        {
            { Arity: > 0 } => "generic",
            { IsStatic: true } => "static",
            { IsFileLocal: true } => "file-local",
            { ContainingType.IsGenericType: true } => "nested in a generic type",
            _ => null
        };

        foreach (var type in _declaration.AncestorsAndSelf().OfType<TypeDeclarationSyntax>())
        {
            if (!type.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                Report(_missingPartial, type.Identifier.GetLocation(), type.Identifier.ValueText, _entity.Name);
            }

            if (type != _declaration && type.Modifiers.Any(SyntaxKind.FileKeyword))
            {
                reason = "file-local";
            }
        }

        if (reason is not null)
        {
            Report(_invalidEntity, _declaration.Identifier.GetLocation(), _entity.Name, reason);
        }

        return _diagnostics.Count == 0;
    }

    public Description Read()
    {
        ReadValues(_entity, GetProperties(_entity, ReportHiding), "");
        return new Description(_navigations, _properties);
    }

    // A marked base in this compilation already reports problems with the properties it reads.
    private bool IsInherited(IPropertySymbol property) => !Same(property.ContainingType, _entity) && Hierarchy(_entity.BaseType)
        .SkipWhile(type => !IsLocal(type) || !type.GetAttributes().Any(IsEntityAttribute))
        .Any(type => Same(type, property.ContainingType));

    private void ReportHiding(IPropertySymbol property, IPropertySymbol hidden)
    {
        _inherited = IsInherited(property);
        string advice = "remove one of them, or override it";
        if (!hidden.ContainingType.GetAttributes().Any(IsEntityAttribute) && FindRefusedType(hidden.Type) is not null)
        {
            string owner = hidden.ContainingType.Name;
            advice += $", or generate the entity from '{owner}' with [OrmEntity(typeof({owner}))]";
        }

        Report(_hiding, GetLocation(property), property.ContainingType.Name, property.Name, hidden.ContainingType.Name, advice);
    }

    // An incomplete branch already has a diagnostic, so its parents must not also be reported as empty.
    private bool ReadValues(ITypeSymbol owner, List<IPropertySymbol> properties, string prefix)
    {
        int first = _properties.Count;
        List<IPropertySymbol>? skipped = null;
        bool complete = true;
        foreach (var property in properties)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (prefix.Length == 0)
            {
                _inherited = IsInherited(property);
            }

            // Relationships are filled after construction, even on classes with a matching constructor parameter.
            if (prefix.Length == 0 && GetNavigationType(property.Type) is { } navigation)
            {
                if (HasSetter(property))
                {
                    _navigations.Add(property.Name);
                }
                else if (IsAutomatic(property))
                {
                    Report(_missingNavigationSetter, GetLocation(property), _entity.Name, property.Name, navigation);
                }

                continue;
            }

            if (!CanRestore(owner, property))
            {
                if (!IsLocal(property) && IsAutomatic(property))
                {
                    (skipped ??= []).Add(property);
                }

                continue;
            }

            string path = prefix + property.Name;
            if (HasError(property.Type))
            {
                Report(_unseenType, GetLocation(property), _entity.Name, path);
                complete = false;
                continue;
            }

            ITypeSymbol type = Unwrap(property.Type);
            bool isRequired = Same(type, property.Type) && (type.IsValueType || property.NullableAnnotation == NullableAnnotation.NotAnnotated);
            if (prefix.Length == 0 && FindRefusedType(type) is { } refusal)
            {
                Refuse(property, refusal.Type, refusal.Inner);
                complete = false;
                continue;
            }

            string typeName = FullName(type);
            var shape = _values.Read(type);
            if (shape.Stored is { } stored)
            {
                _properties.Add(new Property(path, typeName, FullName(stored), isRequired && shape.Required));
                continue;
            }

            int start = _properties.Count;
            bool valid = type.IsAbstract || shape.Members is null || ReadValues(type, shape.Members, path + ".");
            if (_properties.Count == start)
            {
                if (valid)
                {
                    Report(_emptyValue, GetLocation(property), _entity.Name, path,
                        type.Name.Length > 0 ? type.Name : type.ToDisplayString(), shape.Reason ?? ValueCasts.Empty);
                }

                complete = false;
            }
            else if (_properties.Count == start + 1)
            {
                // A wrapper keeps its own identity even when it stores just its inner value.
                Property value = _properties[start];
                _properties[start] = new Property(path, typeName, value.StoredType, isRequired && value.IsRequired);
            }
            else
            {
                _properties.Insert(start, new Property(path, typeName, null, isRequired));
            }
        }

        // A constructor parameter of the base does not restore a property on a derived class.
        _inherited &= prefix.Length != 0;
        // An empty value object already gets one error at the property that holds it.
        if (skipped is not null && (prefix.Length == 0 || _properties.Count > first))
        {
            foreach (var property in skipped)
            {
                Report(_missingSetter, GetLocation(property), _entity.Name, prefix + property.Name, property.ContainingType.Name, owner.Name);
            }
        }

        return complete;
    }

    private void Refuse(IPropertySymbol property, ITypeSymbol type, ITypeSymbol? inner)
    {
        _entities.TryGetValue(FullName(type), out var reference);
        string reason = inner is not null
            ? IsEntity(inner) ? $"'{type.Name}' leads to '{inner.Name}', {Describe(inner)}" : $"'{type.Name}' contains itself"
            : reference.DerivedModel is not null ? $"'{type.Name}' is {Describe(type)}"
            : reference.Entity is { } entity ? $"'{type.Name}' is the model of the entity '{entity}'" : $"'{type.Name}' is an entity";

        string advice;
        if (_model is null && !Same(property.ContainingType, _entity) && !property.ContainingType.GetAttributes().Any(IsEntityAttribute))
        {
            string owner = property.ContainingType.Name;
            advice = $"remove it from '{owner}', or generate the entity from it with [OrmEntity(typeof({owner}))]";
        }
        else if (inner is not null || reference.DerivedModel is not null)
        {
            bool mark = inner is null ? reference.Entity is null : _model is null && IsLocal(type);
            advice = mark ? $"mark '{type.Name}' with [OrmEntity]" : $"list '{type.Name}' too with [assembly: OrmEntity(typeof({type.Name}))]";
            if (inner is not null)
            {
                string prefix = type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: false } ? advice + ", or " : "";
                advice = $"{prefix}take '{inner.Name}' out of it";
            }
        }
        else if (property.Locations.FirstOrDefault()?.SourceTree == _declaration.SyntaxTree
            && _model?.Members.Find(item => item.Name == property.Name) is { } item)
        {
            advice = $"declare it as {type.Name}? or List<{type.Name}>? in '{item.Property.ContainingType.Name}'";
        }
        else
        {
            string name = reference.Entity ?? type.Name;
            advice = $"declare it as {name}? or List<{name}>?";
        }

        Report(_entityAsValue, GetLocation(property), _entity.Name, property.Name, reason, advice);

        string Describe(ITypeSymbol symbol) => _entities.TryGetValue(FullName(symbol), out var target) && target.DerivedModel is { } derived
            ? $"a base class of '{derived}', which is stored as an entity" : "which is stored as an entity";
    }

    private bool CanRestore(ITypeSymbol owner, IPropertySymbol property) => HasSetter(property)
        || owner is INamedTypeSymbol named && named.InstanceConstructors.Where(IsVisible)
            .Any(constructor => constructor.Parameters.Any(parameter => Matches(parameter, property)));

    private bool IsEntity(ITypeSymbol type) => type.GetAttributes().Any(IsEntityAttribute) || _entities.ContainsKey(FullName(type));

    // A closed type can occur along many paths. Only a return to a type still being visited is a cycle.
    private (ITypeSymbol Type, ITypeSymbol? Inner)? FindRefusedType(ITypeSymbol root)
    {
        var positions = new Dictionary<ITypeSymbol, int>(SymbolEqualityComparer.Default);
        var path = new List<(ITypeSymbol Type, bool Expanded)>();
        int nearest = int.MaxValue;
        ITypeSymbol? recursive = null;
        return Visit(Unwrap(root)) ?? (recursive is null ? null : (recursive, recursive));

        (ITypeSymbol Type, ITypeSymbol? Inner)? Visit(ITypeSymbol type)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (positions.TryGetValue(type, out int start))
            {
                if (start >= 0 && start < nearest)
                {
                    int model = FirstOwner(start, cycle: true);
                    Remember(model < 0 ? start : model);
                }

                return null;
            }

            if (IsEntity(type))
            {
                int owner = FirstOwner(0, cycle: false);
                return owner < 0 ? (type, null) : (path[owner].Type, type);
            }

            var value = _values.Read(type);
            positions.Add(type, path.Count);
            path.Add((type, value.Stored is null));
            if (TooDeep(type, maxDepth))
            {
                // With growing type arguments only the definition repeats.
                var repeated = path.GroupBy(static step => step.Type.OriginalDefinition, SymbolEqualityComparer.Default)
                    .FirstOrDefault(static group => group.Count() > 1 && group.First().Expanded);
                Remember(repeated is null ? path.Count - 1 : positions[repeated.First().Type]);
            }
            else
            {
                IEnumerable<ITypeSymbol> parts = value.Stored is null
                    ? (value.Members ?? []).Where(property => CanRestore(type, property)).Select(static property => property.Type)
                    : Same(value.Stored, type) ? Elements(type) : [value.Stored];
                foreach (var part in parts)
                {
                    if (Visit(Unwrap(part)) is { } found)
                    {
                        return found;
                    }
                }
            }

            path.RemoveAt(path.Count - 1);
            positions[type] = -1;
            return null;
        }

        int FirstOwner(int start, bool cycle)
        {
            int model = path.FindIndex(start, static step => step.Expanded
                && step.Type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: false });
            // A generic wrapper cannot be listed, but it can itself be recursive.
            return model >= 0 ? model : path.FindIndex(start, step => step.Expanded
                && (cycle || step.Type is INamedTypeSymbol { IsGenericType: false }));
        }

        void Remember(int index)
        {
            if (index < nearest)
            {
                (nearest, recursive) = (index, path[index].Type);
            }
        }

        static IEnumerable<ITypeSymbol> Elements(ITypeSymbol type) => Arguments(type).Concat(type.AllInterfaces
            .Where(static i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            .Select(static i => i.TypeArguments[0]));

        // A recursive generic can keep growing its arguments without repeating a closed type.
        static bool TooDeep(ITypeSymbol type, int remaining) => remaining == 0 || Arguments(type).Any(arg => TooDeep(arg, remaining - 1));
    }

    private static string? GetNavigationType(ITypeSymbol type)
    {
        if (type.GetAttributes().Any(IsEntityAttribute))
        {
            return type.Name + "?";
        }

        if (type is INamedTypeSymbol { Arity: 1, ContainingType: null } list
            && list.Name is "List" or "IList" or "ICollection" or "IReadOnlyList" or "IReadOnlyCollection" or "IEnumerable"
            && list.ContainingNamespace.ToDisplayString() == "System.Collections.Generic"
            && list.TypeArguments[0].GetAttributes().Any(IsEntityAttribute))
        {
            return $"List<{list.TypeArguments[0].Name}>?";
        }

        return null;
    }

    private bool HasSetter(IPropertySymbol property)
        => property.SetMethod is { } setter && (IsVisible(setter)
            || setter.DeclaredAccessibility is Accessibility.Protected or Accessibility.ProtectedOrInternal);

    private bool IsVisible(IMethodSymbol method)
        => method.DeclaredAccessibility == Accessibility.Public
            || IsLocal(method)
            || method.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal
                && method.ContainingAssembly.GivesAccessTo(_entity.ContainingAssembly);

    private bool IsLocal(ISymbol symbol)
        => SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, _entity.ContainingAssembly);

    private Location GetLocation(IPropertySymbol property)
        => IsLocal(property) && property.Locations.FirstOrDefault() is { IsInSource: true } location
            && location.SourceTree.FilePath != ModelReader.DeclarationPath
            ? location : _model?.Mark ?? _declaration.Identifier.GetLocation();

    private void Report(DiagnosticDescriptor descriptor, Location location, params string[] arguments)
    {
        if (!_inherited)
        {
            _diagnostics.Add(new DiagnosticInfo(descriptor, location, new(arguments)));
        }
    }

    internal sealed record Description(IReadOnlyList<string> Navigations, IReadOnlyList<Property> Properties);

    internal sealed record Property(string Path, string Type, string? StoredType, bool IsRequired);

    internal sealed record DiagnosticInfo(DiagnosticDescriptor Descriptor, Location Location, EquatableArray<string> Arguments);
}
