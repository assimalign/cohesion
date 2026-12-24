using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using static Assimalign.Cohesion.SourceGeneration.Orm.Internal.Symbols;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

internal sealed class Model
{
    public Model(INamedTypeSymbol type, INamedTypeSymbol? own, string ns, Location mark)
    {
        Type = type;
        Own = own;
        Mark = mark;
        Syntax = own?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as TypeDeclarationSyntax;
        Namespace = own is null ? ns : own.ContainingNamespace.IsGlobalNamespace ? "" : own.ContainingNamespace.ToDisplayString();
        Name = own?.Name ?? type.Name + "Entity";
        EntityType = own is not null ? FullName(own) : "global::" + (ns.Length == 0 ? Name : $"{ns}.{Name}");
        HasAccessibility = own?.DeclaringSyntaxReferences.Any(static part => part.GetSyntax() is TypeDeclarationSyntax syntax
            && syntax.Modifiers.Any(static token => token.Kind() is SyntaxKind.InternalKeyword or SyntaxKind.PublicKeyword
                or SyntaxKind.PrivateKeyword or SyntaxKind.ProtectedKeyword)) == true;
    }

    public INamedTypeSymbol Type { get; }
    public INamedTypeSymbol? Own { get; }
    public Location Mark { get; }
    public TypeDeclarationSyntax? Syntax { get; }
    public string Namespace { get; }
    public string Name { get; }
    public string EntityType { get; }
    public bool HasAccessibility { get; }
    public bool IsPublic { get; set; }
    public bool HasMarkedSubclass { get; set; }
    public bool IsAbstract => Type.IsAbstract || Own?.IsAbstract == true;
    public bool HasMark => Own?.GetAttributes().Any(IsEntityAttribute) == true;
    public bool HasBase => Own?.BaseType is { SpecialType: not SpecialType.System_Object };
    public Model? Base { get; set; }
    public List<Model> Children { get; } = [];
    public List<Member> Members { get; } = [];
    public List<(Model Source, string Name)> Inverses { get; } = [];
    public Cast ToModel { get; } = new();
    public Cast ToEntity { get; } = new();
    public bool SetsRequired { get; set; }
    public bool Invalid { get; set; }
    public string? Error { get; set; }

    // Binding the declarations makes even the types of properties in handwritten parts available.
    public INamedTypeSymbol Entity { get; set; } = null!;
    public TypeDeclarationSyntax Declaration { get; set; } = null!;

    public IEnumerable<Model> Parents()
    {
        for (Model? parent = Base; parent is not null; parent = parent.Base)
        {
            yield return parent;
        }
    }

    public Cast GetCast(bool toModel) => toModel ? ToModel : ToEntity;

    public bool HasOperator(ITypeSymbol result, ITypeSymbol parameter)
        => Own?.GetMembers("op_Implicit").OfType<IMethodSymbol>().Any(method => Same(method.ReturnType, result)
            && method.Parameters.Length == 1 && Same(method.Parameters[0].Type, parameter)) == true;

    public sealed class Cast
    {
        public bool IsGenerated { get; set; }
        public Cast? Cycle { get; set; }
        public bool Tracks { get; set; }

        public bool LeadsBack(Cast? target) => Cycle is not null && Cycle == target?.Cycle;
    }

    public sealed class Member
    {
        public Member(IPropertySymbol property, Model? target, bool isList)
        {
            Property = property;
            Target = target;
            IsList = isList;
        }

        public IPropertySymbol Property { get; }
        public string Name => Property.Name;
        public Model? Target { get; }
        public bool IsList { get; }
        public bool CanSet { get; set; }
        public IParameterSymbol? Parameter { get; set; }
        public bool LeadsToModel { get; set; }
        public bool Kept { get; set; }
        public bool Declare { get; set; }
        public IPropertySymbol? Original { get; set; }
        public IPropertySymbol? OnEntity { get; set; }
        public IMethodSymbol? EntitySetter { get; set; }
        public bool CanSetEntity { get; set; }
    }
}
