using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using static Assimalign.Cohesion.SourceGeneration.Orm.Internal.Symbols;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

internal readonly record struct EntityReference(string? Entity, string? DerivedModel);

internal sealed class ModelReader
{
    private static readonly DiagnosticDescriptor _invalidModel = new(
        "COHORM0008", "No entity can be generated from the model",
        "'{0}' gives no entity, because {1}",
        "Orm", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _lostProperty = new(
        "COHORM0009", "Property of the model cannot be set again",
        "'{0}.{1}' is not kept, because the cast to '{2}' cannot set it; {3}",
        "Orm", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    internal const string DeclarationPath = "OrmEntities.g.cs";

    private readonly Compilation _compilation;
    private readonly string _namespace;
    private readonly CancellationToken _token;
    private readonly Dictionary<INamedTypeSymbol, TypeDeclarationSyntax> _marked = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, Model> _models = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<string, EntityReference> _entities = new();
    private readonly Dictionary<string, Model> _names = new();
    private readonly List<EntityReader.DiagnosticInfo> _diagnostics = [];
    private readonly List<Source> _sources = [];
    private readonly HashSet<string> _hints = new(StringComparer.OrdinalIgnoreCase);
    private ILookup<string, INamedTypeSymbol>? _parts;

    private ModelReader(Compilation compilation, string? root, CancellationToken token)
    {
        _compilation = compilation;
        _token = token;
        string name = string.IsNullOrWhiteSpace(root) ? compilation.AssemblyName ?? "" : root!;
        _namespace = string.Join(".", name.Split('.').Where(static part => part.Length > 0).Select(NamespacePart));

        static string NamespacePart(string part)
        {
            string name = SyntaxFacts.IsValidIdentifier(part) ? part
                : new string([.. part.Select(static c => SyntaxFacts.IsIdentifierPartCharacter(c) ? c : '_')]);
            return Identifier(SyntaxFacts.IsIdentifierStartCharacter(name[0]) ? name : "_" + name);
        }
    }

    public static Result Read(ImmutableArray<SyntaxNode> marks, Compilation compilation, string? root, CancellationToken token)
    {
        if (marks.IsEmpty)
        {
            return new Result(default, default);
        }

        var reader = new ModelReader(compilation, root, token);
        reader.FindModels(marks);
        int refused = reader._diagnostics.Count;
        var models = reader._models.Values.OrderBy(static model => model.Parents().Count())
            .ThenBy(static model => model.EntityType, StringComparer.Ordinal).ToList();
        var bound = reader.Declare(models);
        reader.AddMarked(bound);
        reader.AddModels(models, bound);

        // A rejected mark leaves the set of models incomplete. Its consequences would give misleading advice.
        var diagnostics = refused > 0 ? reader._diagnostics.Take(refused) : reader._diagnostics;
        return new Result(new(reader._sources), new(diagnostics.Distinct()));
    }

    private void FindModels(ImmutableArray<SyntaxNode> marks)
    {
        foreach (var syntax in marks.OfType<TypeDeclarationSyntax>())
        {
            if (_compilation.GetSemanticModel(syntax.SyntaxTree).GetDeclaredSymbol(syntax, _token) is { } type
                && !_marked.ContainsKey(type))
            {
                _marked.Add(type, syntax);
            }
        }

        var marked = _marked.Keys.ToArray();
        foreach (var attribute in _compilation.Assembly.GetAttributes().Where(IsEntityAttribute))
        {
            Add(attribute, null);
        }

        foreach (var type in marked)
        {
            foreach (var attribute in type.GetAttributes().Where(IsEntityAttribute))
            {
                if (attribute.ConstructorArguments.Length > 0)
                {
                    Add(attribute, type);
                }
            }
        }

        // A client can see any unmarked base of a handwritten entity. Storing it as a value would lose identity.
        foreach (var type in _marked.Keys)
        {
            foreach (var parent in Hierarchy(type.BaseType).TakeWhile(parent =>
                !parent.GetAttributes().Any(IsEntityAttribute) && !_names.ContainsKey(FullName(parent))))
            {
                string name = FullName(parent);
                if (!_entities.ContainsKey(name))
                {
                    // An abstract base in this project can itself be marked instead of choosing one descendant.
                    _entities.Add(name, parent.IsAbstract && Same(parent.ContainingAssembly, _compilation.Assembly)
                        ? new(null, type.Name) : new(type.Name, null));
                }

                if (_models.TryGetValue(parent, out var model))
                {
                    model.Error ??= AlreadyDerived(type);
                }
            }
        }

        // File order must not affect the branches of a generated conversion.
        foreach (var model in _models.Values.OrderBy(static model => model.EntityType, StringComparer.Ordinal))
        {
            _entities[FullName(model.Type)] = new(model.Name, null);
            foreach (var parent in Hierarchy(model.Type.BaseType))
            {
                if (_models.TryGetValue(parent, out var baseModel))
                {
                    model.Base = baseModel;
                    baseModel.Children.Add(model);
                    break;
                }

                // A value of the base type would discard everything the listed model adds.
                string name = FullName(parent);
                if (!_entities.ContainsKey(name))
                {
                    _entities.Add(name, new(model.Name, model.Type.Name));
                }
            }
        }
    }

    private void Add(AttributeData attribute, INamedTypeSymbol? own)
    {
        if (attribute.ApplicationSyntaxReference is not { } reference)
        {
            return;
        }

        _token.ThrowIfCancellationRequested();
        var mark = reference.GetSyntax(_token).GetLocation();
        if (attribute.ConstructorArguments.Length == 0 || own is null && attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Type, IsNull: true })
        {
            Report(_invalidModel, mark, _compilation.AssemblyName ?? "",
                "an assembly has to name the model, as in [assembly: OrmEntity(typeof(User))]");
            return;
        }

        if (attribute.ConstructorArguments[0].Value is not ITypeSymbol type
            || type is not INamedTypeSymbol { IsUnboundGenericType: true } && HasError(type))
        {
            // The compiler already diagnoses an unknown type.
            return;
        }

        for (var declaring = type as INamedTypeSymbol; declaring is not null; declaring = declaring.ContainingType)
        {
            if (declaring.IsFileLocal)
            {
                string subject = Same(declaring, type) ? "it" : $"'{declaring.Name}'";
                Report(_invalidModel, mark, type.ToDisplayString(), $"{subject} is file-local; make it internal so the generated entity can use it");
                return;
            }
        }

        string? invalid = type switch
        {
            { TypeKind: not TypeKind.Class } => "it is not a class",
            { IsStatic: true } => "it is static",
            INamedTypeSymbol { IsGenericType: true } => "it is generic",
            _ when IsFrameworkType(type) => "it is a type of .NET",
            _ when type.GetAttributes().Any(IsEntityAttribute) => "it is an entity itself",
            _ => null
        };
        if (invalid is not null || type is not INamedTypeSymbol named)
        {
            Report(_invalidModel, mark, type.ToDisplayString(), $"{invalid}; name a non-generic model class with [OrmEntity(typeof(User))]");
            return;
        }

        bool onClass = own is not null;
        if (!onClass)
        {
            var parts = FindParts(named.Name + "Entity");
            if (parts.Length > 1)
            {
                Report(_invalidModel, mark, type.ToDisplayString(), $"'{parts[0]}' and '{parts[1]}' both have the name of its entity; "
                    + $"mark one of them with [OrmEntity(typeof({type.ToDisplayString()}))] instead of the assembly");
                return;
            }

            own = parts.FirstOrDefault();
        }

        if (own is not null)
        {
            _marked.Remove(own);
        }

        if (_models.TryGetValue(named, out var previous))
        {
            Report(_invalidModel, mark, type.ToDisplayString(), $"it is listed twice; keep either this mark or the one for '{previous.Name}'");
            return;
        }

        if (own is { TypeKind: not TypeKind.Class })
        {
            Report(_invalidModel, mark, type.ToDisplayString(),
                $"'{own.ToDisplayString()}' has the name of its entity and is not a class; {ChooseEntityName(type)}");
            return;
        }

        var model = new Model(named, own, _namespace, mark);
        if (_names.TryGetValue(model.EntityType, out var taken))
        {
            string reason = onClass
                ? $"'{model.Name}' names two models; keep one model on the class and give the other a class of its own"
                : $"'{taken.Type.ToDisplayString()}' already has the entity '{model.Name}'; {ChooseEntityName(type)}";
            Report(_invalidModel, mark, type.ToDisplayString(), reason);
            return;
        }

        if (own is not null && IsPublic(own) && !IsPublic(named))
        {
            Report(_invalidModel, mark, type.ToDisplayString(),
                $"'{model.Name}' is public and its conversions would expose a nonpublic model; make '{model.Name}' internal or the model public");
            return;
        }

        if (own is not null && Hierarchy(own.BaseType).Any(parent => Same(parent, named)))
        {
            Report(_invalidModel, mark, type.ToDisplayString(), AlreadyDerived(own));
            return;
        }

        // The generated declaration cannot reproduce a missing partial modifier or an unsupported containing type.
        if (model.Syntax is { } part)
        {
            var reader = new EntityReader(own!, part, _compilation, _entities, null, _token);
            if (!reader.Validate())
            {
                _diagnostics.AddRange(reader.Diagnostics);
                return;
            }
        }

        _names.Add(model.EntityType, model);
        _models.Add(named, model);
    }

    internal static string ChooseEntityName(ITypeSymbol model)
        => $"choose another name with [OrmEntity(typeof({model.ToDisplayString()}))] on a partial class";

    private static string AlreadyDerived(INamedTypeSymbol type)
        => $"'{type.Name}' derives from it already; remove that base class, "
            + $"or mark '{type.Name}' with [OrmEntity] alone and do not list the model";

    private INamedTypeSymbol[] FindParts(string name)
    {
        // Editors often put a partial class in the namespace of its folder.
        _parts ??= _compilation.GetSymbolsWithName(static candidate => candidate.EndsWith("Entity", StringComparison.Ordinal), SymbolFilter.Type, _token)
            .OfType<INamedTypeSymbol>().Where(static type => type is { ContainingType: null, Arity: 0, IsFileLocal: false })
            .ToLookup(static type => type.Name);
        string root = _namespace.Length == 0 ? "global::" + name : $"global::{_namespace}.{name}";
        return [.. _parts[name].Where(type => FullName(type) == root || type.TypeKind == TypeKind.Class
            && !type.GetAttributes().Any(IsEntityAttribute) && type.DeclaringSyntaxReferences.Any(part =>
                part.GetSyntax(_token) is TypeDeclarationSyntax syntax && syntax.Modifiers.Any(SyntaxKind.PartialKeyword)))
            .OrderBy(FullName, StringComparer.Ordinal)];
    }

    private Compilation Declare(List<Model> models)
    {
        var analysis = new ModelAnalysis(_compilation, _models, _entities);
        foreach (var model in models)
        {
            _token.ThrowIfCancellationRequested();
            analysis.Prepare(model);
            analysis.PlanDeclarations(model);
        }

        var compilation = Bind(models);
        foreach (var model in models)
        {
            _token.ThrowIfCancellationRequested();
            analysis.Resolve(model, compilation);
        }

        // An application property can complete a circle in only one of the two conversions.
        ModelGraph.FindCycles(models, toModel: true);
        ModelGraph.FindCycles(models, toModel: false);
        foreach (var model in models)
        {
            ModelAnalysis.CheckCycles(model);
        }

        // Handwritten inverses can mention generated types, and inferred inverses can restrict accessibility.
        ModelGraph.AddInverses(models, compilation);
        ModelGraph.SetAccessibility(models);
        return Bind(models);
    }

    private void AddMarked(Compilation compilation)
    {
        foreach (var marked in _marked)
        {
            var syntax = marked.Value;
            var entity = compilation.GetSemanticModel(syntax.SyntaxTree).GetDeclaredSymbol(syntax, _token);
            if (entity is null)
            {
                continue;
            }

            foreach (var parent in Hierarchy(entity.BaseType))
            {
                if (_names.TryGetValue(FullName(parent), out var generated))
                {
                    generated.HasMarkedSubclass = true;
                    if (generated.IsAbstract && generated.Error is null)
                    {
                        var attribute = marked.Key.GetAttributes().First(IsEntityAttribute);
                        Report(_invalidModel, attribute.ApplicationSyntaxReference!.GetSyntax(_token).GetLocation(), entity.Name,
                            $"'{generated.Name}' is abstract; name the model of '{entity.Name}' with [OrmEntity(typeof({entity.Name}Model))]");
                    }

                    break;
                }
            }

            var reader = new EntityReader(entity, syntax, compilation, _entities, null, _token);
            if (reader.Validate())
            {
                AddSource(entity, syntax, null, reader.Read(), compilation);
            }

            _diagnostics.AddRange(reader.Diagnostics);
        }
    }

    private void AddModels(List<Model> models, Compilation compilation)
    {
        var errors = new HashSet<string>();
        var lost = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var descriptions = new List<(Model Model, EntityReader.Description Description)>();
        foreach (var model in models)
        {
            _token.ThrowIfCancellationRequested();
            var reader = new EntityReader(model.Entity, model.Declaration, compilation, _entities, model, _token);
            descriptions.Add((model, reader.Read()));
            model.Invalid |= model.Base?.Invalid == true || model.Error is not null
                || reader.Diagnostics.Any(static info => info.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);
            if (model.Base?.Invalid == true)
            {
                continue;
            }

            if (model.Error is { } reason)
            {
                if (errors.Add(reason))
                {
                    Report(_invalidModel, model.Mark, model.Type.ToDisplayString(), reason);
                }

                continue;
            }

            foreach (var item in model.Members)
            {
                var property = item.Property;
                if (model.ToModel.IsGenerated && !item.Kept && (item.LeadsToModel || HoldsValue(property)) && lost.Add(property))
                {
                    string prefix = IsAutomatic(property) ? "" : "unless it is computed from others, ";
                    Report(_lostProperty, model.Mark, property.ContainingType.Name, item.Name, model.Type.Name,
                        prefix + $"give it a setter or init, or give '{model.Type.Name}' a constructor parameter named after it");
                }

                if (model.ToEntity.IsGenerated && !model.IsAbstract && item.EntitySetter is not null && !item.CanSetEntity && lost.Add(item.OnEntity!))
                {
                    Report(_lostProperty, model.Mark, item.OnEntity!.ContainingType.Name, item.Name, model.Name,
                        $"give it a setter that '{model.Name}' can call");
                }
            }

            _diagnostics.AddRange(reader.Diagnostics);
        }

        // A failed conversion still supplies its signature, but other casts cannot call its helpers.
        foreach (var (model, description) in descriptions)
        {
            AddSource(model.Entity, model.Declaration, model, description, compilation);
        }
    }

    private void AddSource(INamedTypeSymbol symbol, TypeDeclarationSyntax syntax, Model? model, EntityReader.Description description, Compilation compilation)
    {
        var text = EntityWriter.Write(symbol, syntax, model, description, compilation);
        // Roslyn compares file names without case even though the two class names are distinct.
        string name = symbol.ToDisplayString().Replace("@", "");
        string hint = _hints.Add(name) ? name : $"{name}.{_sources.Count}";
        _sources.Add(new Source(hint + ".g.cs", text));
    }

    private Compilation Bind(List<Model> models)
    {
        if (models.Count == 0)
        {
            return _compilation;
        }

        var text = string.Join("\n", models.Select(EntityWriter.Declare));
        var tree = CSharpSyntaxTree.ParseText(text, (CSharpParseOptions)_compilation.SyntaxTrees.First().Options, DeclarationPath, cancellationToken: _token);
        var compilation = _compilation.AddSyntaxTrees(tree);
        var semantic = compilation.GetSemanticModel(tree);
        var declarations = tree.GetRoot(_token).DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Where(static syntax => !syntax.Members.Any(static member => member is TypeDeclarationSyntax));
        foreach (var pair in models.Zip(declarations, static (model, syntax) => (model, syntax)))
        {
            pair.model.Declaration = pair.syntax;
            pair.model.Entity = semantic.GetDeclaredSymbol(pair.syntax, _token)!;
        }

        return compilation;
    }

    private void Report(DiagnosticDescriptor descriptor, Location location, params string[] arguments)
        => _diagnostics.Add(new EntityReader.DiagnosticInfo(descriptor, location, new(arguments)));

    internal sealed record Result(EquatableArray<Source> Sources, EquatableArray<EntityReader.DiagnosticInfo> Diagnostics);

    internal sealed record Source(string Hint, string Text);
}
