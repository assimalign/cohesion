using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public sealed class MigrationSharedSourceTests
{
    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Shared schema modules: linked helpers retain no process-global state")]
    [InlineData("Defaults")]
    [InlineData("MigrationLowering")]
    [InlineData("Types")]
    public void SharedSource_SchemaModule_ShouldBeLinkSafe(string module)
    {
        // Arrange
        string root = RepositoryRoot();
        string owner = module == "Types" ? "Assimalign.Cohesion.Database.Sql.Language" : "Assimalign.Cohesion.Database.Sql.Schema";
        string directory = Path.Combine(root, "resources/Database", owner, "shared", module);
        if (module == "Types") { directory = Path.Combine(directory, "Semantics"); }
        var files = Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories);

        // Act / Assert: inspect every file, including future additions to the selected module.
        files.ShouldNotBeEmpty();
        foreach (string file in files)
        {
            IsLinkSafe(File.ReadAllText(file)).ShouldBeTrue(file);
        }
        string[] consumers = module == "Types"
            ? ["resources/Database/Assimalign.Cohesion.Database.Sql/src/Assimalign.Cohesion.Database.Sql.csproj",
               "sdks/Assimalign.Cohesion.Sdk.Database/Tasks/src/Assimalign.Cohesion.Sdk.Database.Tasks.csproj"]
            : ["resources/Database/Assimalign.Cohesion.Database.Sql.Schema/src/Assimalign.Cohesion.Database.Sql.Schema.csproj",
               "sdks/Assimalign.Cohesion.Sdk.Database/Tasks/src/Assimalign.Cohesion.Sdk.Database.Tasks.csproj"];
        foreach (string consumer in consumers)
        {
            bool linked = XDocument.Load(Path.Combine(root, consumer)).Descendants("CohesionSharedSource").Any(item =>
                (string?)item.Attribute("Include") == owner && (string?)item.Attribute("Module") == module);
            linked.ShouldBe(module != "MigrationLowering" || !consumer.StartsWith("sdks/", StringComparison.Ordinal), consumer);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Shared source guard: mutable state and identity-bearing objects are refused")]
    [InlineData("internal static class Helper { private static int _counter; }")]
    [InlineData("internal static class Helper { private static readonly object _sync = new(); }")]
    [InlineData("internal static class Helper { internal static object Instance { get; } = new(); }")]
    [InlineData("internal class Helper { }")]
    [InlineData("internal static class Helper { internal static event System.Action? Changed; }")]
    [InlineData("internal static class Helper { internal static void Run() { lock (new object()) { } } }")]
    [InlineData("internal static class Helper { static Helper() { System.Console.WriteLine(1); } }")]
    [InlineData("internal static class Helper { [System.Runtime.CompilerServices.ModuleInitializer] internal static void Init() { } }")]
    [InlineData("internal static class Helper { [global::System.Runtime.CompilerServices.ModuleInitializerAttribute] internal static void Init() { } }")]
    [InlineData("using Init = System.Runtime.CompilerServices.ModuleInitializerAttribute; internal static class Helper { [Init] internal static void Run() { } }")]
    public void IsLinkSafe_StatefulSource_ShouldRefuse(string source)
    {
        // Arrange / Act / Assert
        IsLinkSafe(source).ShouldBeFalse();
    }

    private static bool IsLinkSafe(string source)
    {
        var syntax = CSharpSyntaxTree.ParseText(source).GetRoot();
        return syntax.DescendantNodes().OfType<TypeDeclarationSyntax>().All(type => type is ClassDeclarationSyntax && type.Modifiers.Any(SyntaxKind.StaticKeyword) && type.BaseList is null) &&
            syntax.DescendantNodes().OfType<FieldDeclarationSyntax>().All(field => field.Modifiers.Any(SyntaxKind.ConstKeyword)) &&
            syntax.DescendantNodes().OfType<PropertyDeclarationSyntax>().All(property => property.Modifiers.Any(SyntaxKind.StaticKeyword) && property.ExpressionBody is not null) &&
            !syntax.DescendantNodes().Any(node => node is LockStatementSyntax or EventDeclarationSyntax or EventFieldDeclarationSyntax or
                ConstructorDeclarationSyntax or EnumDeclarationSyntax or DelegateDeclarationSyntax) && IsInitializationFree(syntax);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Shared modules: every SDK and SQL link has no static constructors or module initializers")]
    public void SharedSource_AllModules_ShouldHaveNoInitializers()
    {
        // Arrange: derive modules from both consumers so a new link cannot escape the guard.
        string root = RepositoryRoot();
        string[] consumers =
        [
            "sdks/Assimalign.Cohesion.Sdk.Database/Tasks/src/Assimalign.Cohesion.Sdk.Database.Tasks.csproj",
            "resources/Database/Assimalign.Cohesion.Database.Sql/src/Assimalign.Cohesion.Database.Sql.csproj",
        ];
        var modules = consumers.SelectMany(consumer => XDocument.Load(Path.Combine(root, consumer)).Descendants("CohesionSharedSource"))
            .Select(item => (Owner: (string?)item.Attribute("Include"), Module: (string?)item.Attribute("Module"))).Distinct().ToArray();

        // Act / Assert: static field/property initializers are allowed outside the stricter schema modules.
        modules.ShouldNotBeEmpty();
        foreach (var module in modules)
        {
            module.Owner.ShouldNotBeNullOrWhiteSpace();
            module.Module.ShouldNotBeNullOrWhiteSpace();
            var owners = new[] { "libraries", "resources" }.SelectMany(ownerRoot =>
                Directory.EnumerateFiles(Path.Combine(root, ownerRoot), module.Owner + ".csproj", SearchOption.AllDirectories)).ToArray();
            owners.Length.ShouldBe(1, module.Owner);
            string directory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(owners[0])!, "..", "shared", module.Module));
            Directory.Exists(directory).ShouldBeTrue(directory);
            var files = Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories);
            files.ShouldNotBeEmpty(directory);
            var sources = files.Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot()).ToArray();
            IsInitializationFree(sources).ShouldBeTrue(directory);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Initializer guard: static constructors and module initializers are refused")]
    [InlineData("internal static class Helper { static Helper() { } }")]
    [InlineData("using Init = System.Runtime.CompilerServices.ModuleInitializerAttribute; internal static class Helper { [Init] internal static void Run() { } }")]
    [InlineData("using InitAttribute = System.Runtime.CompilerServices.ModuleInitializerAttribute; internal static class Helper { [Init] internal static void Run() { } }")]
    public void IsInitializationFree_InitializerSource_ShouldRefuse(string source)
    {
        // Arrange / Act / Assert
        IsInitializationFree(CSharpSyntaxTree.ParseText(source).GetRoot()).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Initializer guard: aliases in another module file are refused")]
    [InlineData("using Init = System.Runtime.CompilerServices.ModuleInitializerAttribute;")]
    [InlineData("global using Init = System.Runtime.CompilerServices.ModuleInitializerAttribute;")]
    [InlineData("using InitAttribute = System.Runtime.CompilerServices.ModuleInitializerAttribute;")]
    [InlineData("global using InitAttribute = System.Runtime.CompilerServices.ModuleInitializerAttribute;")]
    public void IsInitializationFree_CrossFileAlias_ShouldRefuse(string alias)
    {
        // Arrange: aliases belong to the module, including Attribute-suffix lookup across files.
        var sources = new[] { alias, "internal static class Helper { [Init] internal static void Run() { } }" }
            .Select(source => CSharpSyntaxTree.ParseText(source).GetRoot()).ToArray();

        // Act / Assert
        IsInitializationFree(sources).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Initializer guard: immutable field and property initialization stays allowed outside schema modules")]
    [InlineData("internal static class Helper { private static readonly int[] _values = [1, 2]; }")]
    [InlineData("internal static class Helper { internal static string Value { get; } = string.Empty; }")]
    public void IsInitializationFree_StaticDataInitializer_ShouldAllow(string source)
    {
        // Arrange / Act / Assert
        IsInitializationFree(CSharpSyntaxTree.ParseText(source).GetRoot()).ShouldBeTrue();
        IsLinkSafe(source).ShouldBeFalse();
    }

    private static bool IsInitializationFree(params SyntaxNode[] sources)
    {
        var initializers = sources.SelectMany(syntax => syntax.DescendantNodes().OfType<UsingDirectiveSyntax>())
            .Where(item => item.Alias is not null && item.Name?.DescendantTokens().Any(token =>
                token.ValueText is "ModuleInitializer" or "ModuleInitializerAttribute") == true)
            .Select(item => item.Alias!.Name.Identifier.ValueText)
            .SelectMany(name => name.EndsWith("Attribute", StringComparison.Ordinal) ? new[] { name, name[..^9] } : new[] { name })
            .Append("ModuleInitializer").Append("ModuleInitializerAttribute").ToHashSet(StringComparer.Ordinal);
        return sources.All(syntax => !syntax.DescendantNodes().OfType<ConstructorDeclarationSyntax>().Any(constructor => constructor.Modifiers.Any(SyntaxKind.StaticKeyword)) &&
            !syntax.DescendantNodes().OfType<AttributeSyntax>().Any(attribute =>
                attribute.Name.DescendantTokens().Any(token => initializers.Contains(token.ValueText))));
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Migration resources: binding and task parse keys have identical owning package and SDK text")]
    public void ErrorMessages_MigrationBindings_ShouldMatchEngineResources()
    {
        // Arrange
        string root = RepositoryRoot();
        string engine = Path.Combine(root, "resources/Database/Assimalign.Cohesion.Database.Sql/src");
        string schema = Path.Combine(root, "resources/Database/Assimalign.Cohesion.Database.Sql.Schema/src");
        string sdk = Path.Combine(root, "sdks/Assimalign.Cohesion.Sdk.Database/Tasks/src");
        var expected = XDocument.Load(Path.Combine(engine, "Properties/ErrorMessages.resx")).Descendants("data")
            .ToDictionary(item => (string)item.Attribute("name")!, item => item.Element("value")!.Value);
        var portable = XDocument.Load(Path.Combine(schema, "Properties/ErrorMessages.resx")).Descendants("data")
            .ToDictionary(item => (string)item.Attribute("name")!, item => item.Element("value")!.Value);
        var actual = XDocument.Load(Path.Combine(sdk, "Properties/ErrorMessages.resx")).Descendants("data")
            .ToDictionary(item => (string)item.Attribute("name")!, item => item.Element("value")!.Value);

        // Act: inspect both consumers so a new resource reference cannot escape the contract.
        var bindingKeys = new[] { schema, sdk }.SelectMany(directory => new[] { "SqlDefaultLiteralErrorMessages", "SqlTypeModifierErrorMessages" }
            .SelectMany(binding => Regex.Matches(File.ReadAllText(Path.Combine(directory, "Internal", binding + ".cs")),
                @"ModelErrorMessages\.(\w+)").Select(match => match.Groups[1].Value)));
        var parse = Methods(Path.Combine(sdk, "Tasks/DatabaseTask.CreateMigration.cs"))
            .Single(method => method.Identifier.ValueText == "ParseMigrationStatement");
        var parseKeys = Regex.Matches(parse.Body!.ToString(), @"ErrorMessages\.(\w+)").Select(match => match.Groups[1].Value).ToArray();
        var keys = bindingKeys.Concat(parseKeys).Distinct().ToArray();

        // Assert
        parseKeys.ShouldNotBeEmpty();
        keys.ShouldNotBeEmpty();
        foreach (string key in keys)
        {
            actual.ShouldContainKey(key);
            actual[key].ShouldBe(parseKeys.Contains(key) ? expected[key] : portable[key], key);
        }
    }

    private static MethodDeclarationSyntax[] Methods(string file)
        => CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();

    private static string RepositoryRoot([CallerFilePath] string source = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../../.."));
}
