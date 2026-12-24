using System;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Shouldly;
using Xunit;

using static Assimalign.Cohesion.SourceGeneration.Orm.Tests.EntityGeneratorHarness;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Tests;

/// <summary>
/// Checks where a declaration or property is refused and what remains usable after a refusal.
/// </summary>
public sealed class EntityDiagnosticTests
{
    private const string displayPrefix = "Cohesion Test [SourceGeneration.Orm] - EntityGenerator: ";

    private const string account = """
        public class Account
        {
            public int Id { get; private set; }
            public int Rank { get; internal set; }
            public int Number { get; } = 1;
            public int Computed => Id + 1;
            public int Explicit { get => field; } = 2;
            public Details Info { get; init; } = new("");
        }

        public class Details
        {
            public Details(string code) => Code = code;

            public string Code { get; private set; }
            public int Count { get; private set; }
            public int Size { get; internal set; }
        }
        """;

    private const string customer = """
        using Assimalign.Cohesion.Orm;

        [OrmEntity] public partial class Customer : Account { }
        """;

    private const string document = """
        public class Document
        {
            public int Id { get; private set; }
            public string? Title { get; init; }
        }
        """;

    [Theory(DisplayName = displayPrefix + "Should identify the declaration that needs to be partial")]
    [InlineData("[OrmEntity] public class Invoice { }", "Invoice")]
    [InlineData("public struct Store { [OrmEntity] public partial record Invoice; }", "Store")]
    public void Generate_WithMissingPartial_ShouldReportTheOffendingType(string declaration, string identifier)
    {
        string source = "using Assimalign.Cohesion.Orm;\n\n" + declaration;

        var run = Run(source);

        Check(run.Diagnostics.Single(), source, identifier, "COHORM0001",
            $"'{identifier}' has to be partial, so that the build can describe the entity 'Invoice'");
        run.Result.GeneratedSources.ShouldBeEmpty();
    }

    [Fact(DisplayName = displayPrefix + "Should report each missing partial once")]
    public void Generate_WithSeveralNonPartialTypes_ShouldReportEachIdentifier()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public class Store
            {
                public record Container
                {
                    [OrmEntity] public class Invoice { }
                }
            }
            """;

        var run = Run(source);

        string[] identifiers = ["Store", "Container", "Invoice"];
        var diagnostics = run.Diagnostics.OrderBy(d => d.Location.SourceSpan.Start).ToArray();
        diagnostics.Length.ShouldBe(identifiers.Length);
        for (int i = 0; i < identifiers.Length; i++)
        {
            Check(diagnostics[i], source, identifiers[i], "COHORM0001",
                $"'{identifiers[i]}' has to be partial, so that the build can describe the entity 'Invoice'");
        }
        run.Result.GeneratedSources.ShouldBeEmpty();
    }

    [Theory(DisplayName = displayPrefix + "Should refuse an unsupported entity declaration at its identifier")]
    [InlineData("[OrmEntity] public partial class Invoice<T> { }", "generic")]
    [InlineData("[OrmEntity] public static partial class Invoice { }", "static")]
    [InlineData("[OrmEntity] file partial class Invoice { }", "file-local")]
    [InlineData("file partial class Outer { [OrmEntity] public partial class Invoice { } }", "file-local")]
    [InlineData("public partial class Outer<T> { public partial class Inner { [OrmEntity] public partial class Invoice { } } }", "nested in a generic type")]
    public void Generate_WithUnsupportedClass_ShouldExplainTheReason(string declaration, string reason)
    {
        string source = "using Assimalign.Cohesion.Orm;\n\n" + declaration;

        var run = Run(source);

        Check(run.Diagnostics.Single(), source, "Invoice", "COHORM0002", $"'Invoice' cannot be an entity, because it is {reason}");
        run.Result.GeneratedSources.ShouldBeEmpty();
    }

    [Theory(DisplayName = displayPrefix + "Should refuse marked entities even without relationships")]
    [InlineData("Customer[]")]
    [InlineData("System.Collections.Generic.HashSet<Customer?>")]
    [InlineData("Group<Customer>.Members")]
    [InlineData("Customers")]
    [InlineData("ICustomers")]
    public void Generate_WithEntityAsValue_ShouldSuggestTheRelationship(string type)
    {
        string source = $$"""
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Customer { }

            public class Customers : System.Collections.ObjectModel.Collection<Customer> { }
            public interface ICustomers : System.Collections.Generic.IReadOnlyList<Customer> { }

            public class Group<T>
            {
                public class Members : System.Collections.Generic.List<T> { }
            }

            [OrmEntity] public partial record Invoice(int Id, {{type}} Buyer);
            """;

        var run = Run(source, "Invoice");

        Check(run.Diagnostics.Single(), source, "Buyer", "COHORM0003",
            "'Invoice.Buyer' cannot be stored as a value, because 'Customer' is an entity; declare it as Customer? or List<Customer>?");
        Probe(run.Output).Properties.ShouldBe(["Id: Int32"]);
    }

    [Theory(DisplayName = displayPrefix + "Should refuse the first entity in a stored type at any depth")]
    [InlineData("Dictionary<int, Item>", "Item")]
    [InlineData("System.Lazy<Item>", "Item")]
    [InlineData("KeyValuePair<string, Item>", "Item")]
    [InlineData("System.Tuple<Item, int>", "Item")]
    [InlineData("List<List<Item>>", "Item")]
    [InlineData("(Item, int)", "Item")]
    [InlineData("Group<int>.Pairs<Item>", "Item")]
    [InlineData("List<Group<Other[]>.Pairs<Item>>", "Other")]
    [InlineData("Dictionary<Other, Item>", "Other")]
    [InlineData("Related<Item>", "Item")]
    public void Generate_WithEntitiesInSingleValue_ShouldNameOnlyTheFirstEntity(string type, string refused)
    {
        string source = $$"""
            using System.Collections.Generic;

            using Assimalign.Cohesion.Orm;

            public class Group<T>
            {
                public class Pairs<U> : List<(T, U)> { }
            }

            public class Related<T> : List<T>
            {
                public Other? Owner { get; set; }
            }

            [OrmEntity] public partial class Other { }
            [OrmEntity] public partial record Item(int Id, {{type}} Entries);
            """;

        var run = Run(source, "Item");

        Check(run.Diagnostics.Single(), source, "Entries", "COHORM0003",
            $"'Item.Entries' cannot be stored as a value, because '{refused}' is an entity; declare it as {refused}? or List<{refused}>?");
        Probe(run.Output).Properties.ShouldBe(["Id: Int32"]);
    }

    [Fact(DisplayName = displayPrefix + "Should inspect the elements of a stored list without reading its other properties")]
    public void Generate_WithCollectionOfValues_ShouldKeepTheList()
    {
        var run = Run("""
            using Assimalign.Cohesion.Orm;

            public class Related<T> : System.Collections.Generic.List<T> { public Item? Owner { get; set; } }
            [OrmEntity] public partial record Item(System.Collections.Generic.List<Related<int>[]> Values);
            """, "Item");

        run.Read().Properties.ShouldBe(["Values: Related`1[][]"]);
    }

    [Fact(DisplayName = displayPrefix + "Should suggest marking the abstract base of a handwritten entity")]
    public void Generate_WithUnmarkedAbstractBase_ShouldSuggestTheBase()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public abstract class NotificationEntity { }
            [OrmEntity] public partial class NoticeEntity : NotificationEntity { }
            [OrmEntity] public partial record User(NotificationEntity? Latest);
            """;

        var run = Run(source);

        Check(run.Diagnostics.Single(), source, "Latest", "COHORM0003",
            "'User.Latest' cannot be stored as a value, because 'NotificationEntity' is a base class of 'NoticeEntity', which is stored as an entity; mark 'NotificationEntity' with [OrmEntity]");
    }

    [Fact(DisplayName = displayPrefix + "Should treat an inherited relationship as evidence of an entity")]
    public void Generate_WithInheritedRelationship_ShouldRefuseTheUnmarkedValue()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public class Person
            {
                public System.Collections.Generic.List<Invoice>? Peers { get; set; }
            }

            public class Customer : Person { }
            public record Details(Customer Buyer);

            [OrmEntity] public partial record Invoice(Details Info);
            """;

        var run = Run(source, "Invoice");

        Check(run.Diagnostics.Single(), source, "Info", "COHORM0003",
            "'Invoice.Info' cannot be stored as a value, because 'Details' leads to 'Invoice', which is stored as an entity; mark 'Details' with [OrmEntity], or take 'Invoice' out of it");
        Probe(run.Output).Properties.ShouldBeEmpty();
    }

    [Theory(DisplayName = displayPrefix + "Should identify the recursive value at the property of the entity")]
    [InlineData("Branch?")]
    [InlineData("Branch[]")]
    [InlineData("System.Collections.Generic.List<Branch[]>")]
    public void Generate_WithRecursiveValues_ShouldReportOnlyTheCycle(string type)
    {
        string source = $$"""
            using Assimalign.Cohesion.Orm;

            public record Branch(Twig Child);
            public record Twig({{type}} Back);

            [OrmEntity] public partial record Tree(Branch Root, string Label);
            """;

        var run = Run(source, "Tree");

        Check(run.Diagnostics.Single(), source, "Root", "COHORM0003",
            "'Tree.Root' cannot be stored as a value, because 'Branch' contains itself; mark 'Branch' with [OrmEntity], or take 'Branch' out of it");
        Probe(run.Output).Properties.ShouldBe(["Label: String"]);
    }

    /// <summary>
    /// A recursive generic can repeat its definition without repeating a closed type.
    /// </summary>
    /// <param name="declarations">The recursive types.</param>
    /// <param name="type">The definition that causes the recursion.</param>
    /// <param name="root">The property type when a wrapper leads to the recursion.</param>
    [Theory(DisplayName = displayPrefix + "Should stop a recursive declaration even when the type argument grows")]
    [InlineData("public record Node<T>(List<Node<T>>? Next);", "Node")]
    [InlineData("public record Node<T>(Node<List<T>>? Next);", "Node")]
    [InlineData("public record Node<T>(Link<T> Child); public record Link<T>(Node<List<T>>? Next);", "Node")]
    [InlineData("public record Box<T>(T Content); public record Boxed<T>(Box<Boxed<List<T>>>? Next);", "Boxed")]
    [InlineData("public class Chain<T> { public T? Item { get; set; } } public class Link<T> : Chain<Link<List<T>>> { }", "Link")]
    [InlineData("public record Holder(Node<int> Inner); public record Node<T>(Node<List<T>>? Next);", "Node", "Holder")]
    [InlineData("public record Node<T>(List<Node<T>>? Next);", "Node", "List<Node<int>>")]
    public void Generate_WithExpandingGeneric_ShouldRefuseTheRecursiveMember(string declarations, string type, string? root = null)
    {
        string source = $$"""
            using System.Collections.Generic;

            using Assimalign.Cohesion.Orm;

            {{declarations}}

            [OrmEntity] public partial record Tree({{root ?? type + "<int>"}} Root);
            """;

        var run = Run(source, "Tree");

        Check(run.Diagnostics.Single(), source, "Root", "COHORM0003",
            $"'Tree.Root' cannot be stored as a value, because '{type}' contains itself; take '{type}' out of it");
        Probe(run.Output).Properties.ShouldBeEmpty();
    }

    [Fact(DisplayName = displayPrefix + "Should locate an empty value at its nested property")]
    public void Generate_WithNoRestorableMembers_ShouldRefuseOnlyTheEmptyValue()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public class Empty
            {
                public string Computed => "";
                public int WriteOnly { set { } }
            }

            public record Details(Empty Unusable);

            [OrmEntity] public partial record Invoice(int Number, Details Info);
            """;

        var run = Run(source, "Invoice");

        Check(run.Diagnostics.Single(), source, "Unusable", "COHORM0004",
            "'Invoice.Info.Unusable' cannot be stored, because 'Empty' has no property that can be read and set again; give its properties init setters, or give it casts to and from the type to store, such as string; what another generator writes in this project cannot be seen here");
        Probe(run.Output).Properties.ShouldBe(["Number: Int32"]);
    }

    [Theory(DisplayName = displayPrefix + "Should point to the entity when the refused property comes from another project")]
    [InlineData("Customer", false)]
    [InlineData("Customer", true)]
    [InlineData("Empty", false)]
    [InlineData("Empty", true)]
    public void Generate_WithInvalidExternalProperty_ShouldUseTheEntityLocation(string type, bool projectReference)
    {
        string domain = $$"""
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Parent { }
            public class Customer
            {
                public Parent? Parent { get; init; }
            }
            public class Empty { }
            public class Document
            {
                public {{type}}? Buyer { get; set; }
            }
            """;
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity]
            public partial class Invoice : Document { }
            """;
        var external = Compile(domain, "Domain");
        byte[] implementation = Emit(external);
        MetadataReference reference = projectReference ? external.ToMetadataReference() : MetadataReference.CreateFromImage(implementation);

        var run = Run(source, "Invoice", reference);

        var (id, message) = type == "Customer"
            ? ("COHORM0003", "'Invoice.Buyer' cannot be stored as a value, because 'Customer' leads to 'Parent', which is stored as an entity; remove it from 'Document', or generate the entity from it with [OrmEntity(typeof(Document))]")
            : ("COHORM0004", "'Invoice.Buyer' cannot be stored, because 'Empty' has no property that can be read and set again; give its properties init setters, or give it casts to and from the type to store, such as string; what another generator writes in this project cannot be seen here");
        Check(run.Diagnostics.Single(), source, "Invoice", id, message);
        Probe(run.Output, implementation).Properties.ShouldBeEmpty();
    }

    [Theory(DisplayName = displayPrefix + "Should warn for external automatic properties without a visible setter or matching constructor")]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_WithHiddenSetters_ShouldWarnForEachLostValue(bool referenceAssembly)
    {
        var domain = Compile(account, "Domain");
        byte[] implementation = Emit(domain);
        byte[] reference = referenceAssembly ? Emit(domain, referenceAssembly: true) : implementation;

        var run = Run(customer, "Customer", MetadataReference.CreateFromImage(reference));

        var warnings = run.Diagnostics.OrderBy(d => d.GetMessage(), StringComparer.Ordinal).ToArray();
        warnings.Length.ShouldBe(5);
        CheckWarning(warnings[0], customer, "Customer", "Id", "Account");
        CheckWarning(warnings[1], customer, "Customer", "Info.Count", "Details", "Details");
        CheckWarning(warnings[2], customer, "Customer", "Info.Size", "Details", "Details");
        CheckWarning(warnings[3], customer, "Customer", "Number", "Account");
        CheckWarning(warnings[4], customer, "Customer", "Rank", "Account");
        Probe(run.Output, implementation).Properties.ShouldBe(["Info: String"]);
    }

    [Fact(DisplayName = displayPrefix + "Should read nonpublic setters locally and skip local get-only properties silently")]
    public void Generate_WithLocalProperties_ShouldNotWarn()
    {
        var run = Run(customer, "Customer", secondPart: account);

        run.Read().Properties.ShouldBe(["Id: Int32", "Rank: Int32", "Info.Code: String", "Info.Count: Int32", "Info.Size: Int32"]);
    }

    [Theory(DisplayName = displayPrefix + "Should report only the empty value object when all its setters are hidden")]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_WithEmptyExternalValue_ShouldOmitMemberWarnings(bool referenceAssembly)
    {
        const string domain = """
            public class Details
            {
                public int Count { get; private set; }
                public int Size { get; internal set; }
            }
            """;
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial record Item(int Id, Details Info);
            """;
        var assembly = Compile(domain, "Domain");
        byte[] reference = Emit(assembly, referenceAssembly);

        var run = Run(source, "Item", MetadataReference.CreateFromImage(reference));

        Check(run.Diagnostics.Single(), source, "Info", "COHORM0004",
            "'Item.Info' cannot be stored, because 'Details' has no property that can be read and set again; give its properties init setters, or give it casts to and from the type to store, such as string; what another generator writes in this project cannot be seen here");
        Probe(run.Output, Emit(assembly)).Properties.ShouldBe(["Id: Int32"]);
    }

    [Theory(DisplayName = displayPrefix + "Should let one class silence a warning and keep both entity contracts")]
    [InlineData("#pragma warning disable COHORM0005", "#pragma warning restore COHORM0005")]
    [InlineData("[System.Diagnostics.CodeAnalysis.SuppressMessage(\"Orm\", \"COHORM0005\")]", "")]
    public void Generate_WithSuppression_ShouldWarnOnlyForTheOtherClass(string before, string after)
    {
        string source = $$"""
            using Assimalign.Cohesion.Orm;

            {{before}}
            [OrmEntity] public partial class Draft : Document { }
            {{after}}
            [OrmEntity] public partial class Invoice : Document { }
            """;
        byte[] reference = Emit(Compile(document, "Domain"));

        var run = Run(source, "Draft", MetadataReference.CreateFromImage(reference));

        var warnings = run.Diagnostics.OrderBy(warning => warning.Location.SourceSpan.Start).ToArray();
        warnings.Select(warning => warning.IsSuppressed).ShouldBe([true, false]);
        CheckWarning(warnings[0], source, "Draft", "Id", "Document");
        CheckWarning(warnings[1], source, "Invoice", "Id", "Document");
        run.Result.GeneratedSources.Length.ShouldBe(2);
        Probe(run.Output, reference).Properties.ShouldBe(["Title: String?"]);
    }

    [Fact(DisplayName = displayPrefix + "Should honor a pragma on the marked partial declaration in another file")]
    public void Generate_WithAttributeOnSecondPart_ShouldLocateTheWarningOnThatPart()
    {
        const string marked = """
            using Assimalign.Cohesion.Orm;

            #pragma warning disable COHORM0005
            [OrmEntity] public partial class Invoice : Document { }
            """;
        byte[] reference = Emit(Compile(document, "Domain"));

        var run = Run("public partial class Invoice { }", "Invoice", MetadataReference.CreateFromImage(reference), marked);

        var warning = run.Diagnostics.Single();
        warning.Id.ShouldBe("COHORM0005");
        warning.Location.GetLineSpan().Path.ShouldBe("Part.cs");
        warning.IsSuppressed.ShouldBeTrue();
        Probe(run.Output, reference).Properties.ShouldBe(["Title: String?"]);
    }

    [Theory(DisplayName = displayPrefix + "Should keep the generated file and report the warning in the current compilation after an edit")]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_AfterEditWithWarning_ShouldKeepTheFile(bool replaceEntityTree)
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Invoice : Document { }
            """;
        var unrelated = Parse("class Other { }", "Other.cs");
        var compilation = Compile(source).AddSyntaxTrees(unrelated)
            .AddReferences(MetadataReference.CreateFromImage(Emit(Compile(document, "Domain"))));
        var driver = CreateDriver().RunGenerators(compilation);
        var first = driver.GetRunResult().Results.Single();
        var changed = replaceEntityTree
            ? compilation.ReplaceSyntaxTree(compilation.SyntaxTrees.First(), Parse("\n" + source, "Entities.cs"))
            : compilation.ReplaceSyntaxTree(unrelated, Parse("class Renamed { }", "Other.cs"));

        driver = driver.RunGeneratorsAndUpdateCompilation(changed, out var output, out var diagnostics);

        output.GetDiagnostics().ShouldBeEmpty();
        CheckWarning(first.Diagnostics.Single(), source, "Invoice", "Id", "Document");
        CheckWarning(diagnostics.Single(), changed.SyntaxTrees.First().ToString(), "Invoice", "Id", "Document");
        diagnostics.Single().Location.SourceTree.ShouldBeSameAs(changed.SyntaxTrees.First());
        var second = driver.GetRunResult().Results.Single();
        second.GeneratedSources.Single().SourceText.ShouldBeSameAs(first.GeneratedSources.Single().SourceText);
        if (!replaceEntityTree)
        {
            second.TrackedOutputSteps.Values.SelectMany(steps => steps).SelectMany(step => step.Outputs)
                .ShouldAllBe(output => output.Reason == IncrementalStepRunReason.Cached);
        }
    }

    [Theory(DisplayName = displayPrefix + "Should require a setter even when a constructor or initializer fills a relationship")]
    [InlineData("Item?", "Item?", "")]
    [InlineData("System.Collections.Generic.List<Item?>?", "List<Item>?", " = [];")]
    [InlineData("System.Collections.Generic.IReadOnlyList<Item>", "List<Item>?", "")]
    public void Generate_WithGetOnlyNavigation_ShouldIdentifyTheProperty(string type, string suggested, string initializer)
    {
        string source = $$"""
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Item
            {
                public {{type}} Related { get; }{{initializer}}
                public Item({{type}} related) => Related = related;
                public Item? Computed => null;
            }
            """;

        var run = Run(source, "Item");

        Check(run.Diagnostics.Single(), source, "Related", "COHORM0006",
            $"'Item.Related' leads to an entity but has no setter that this project can see, so a query cannot fill it; declare it as '{suggested} Related {{ get; set; }}'");
        Probe(run.Output).Navigations.ShouldBeEmpty();
    }

    [Theory(DisplayName = displayPrefix + "Should require a visible setter for an inherited relationship in another project")]
    [InlineData("implementation")]
    [InlineData("reference")]
    [InlineData("project")]
    public void Generate_WithExternalRelationships_ShouldReportHiddenSettersAtTheEntity(string kind)
    {
        const string domain = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Account { }
            public class Document
            {
                public Account? Owner { get; set; }
                public Account? Author { get; init; }
                public Account? Editor { get; protected set; }
                public Account? Reviewer { get; protected internal set; }
                public Account? Buyer { get; private set; }
                public Account? Customer { get; internal set; }
                public System.Collections.Generic.IList<Account>? Readers { get; } = [];
                public Account? Computed => Owner;
            }
            """;
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Invoice : Document { }
            """;
        var assembly = Compile(domain, "Domain");
        MetadataReference reference = kind == "project"
            ? assembly.ToMetadataReference()
            : MetadataReference.CreateFromImage(Emit(assembly, referenceAssembly: kind == "reference"));

        var run = Run(source, "Invoice", reference);

        string[] names = ["Buyer", "Customer", "Readers"];
        var diagnostics = run.Diagnostics.OrderBy(d => d.GetMessage(), StringComparer.Ordinal).ToArray();
        diagnostics.Length.ShouldBe(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            string type = i == 2 ? "List<Account>?" : "Account?";
            Check(diagnostics[i], source, "Invoice", "COHORM0006",
                $"'Invoice.{names[i]}' leads to an entity but has no setter that this project can see, so a query cannot fill it; declare it as '{type} {names[i]} {{ get; set; }}'");
        }

        Probe(run.Output, Emit(assembly)).Navigations.ShouldBe(["Owner", "Author", "Editor", "Reviewer"]);
    }

    [Theory(DisplayName = displayPrefix + "Should treat a restorable relationship in a value object as evidence of an entity")]
    [InlineData("public record Detail(Item? Parent);")]
    [InlineData("public class Detail { public Item? Parent { get; private set; } }")]
    [InlineData("public class Detail { public Detail(Item? parent) => Parent = parent; public Item? Parent { get; } }")]
    public void Generate_WithRestorableReference_ShouldSuggestMarkingItsOwner(string declaration)
    {
        string source = $$"""
            using Assimalign.Cohesion.Orm;
            {{declaration}}
            [OrmEntity] public partial record Item(Detail Info);
            """;

        var run = Run(source);

        Check(run.Diagnostics.Single(), source, "Info", "COHORM0003",
            "'Item.Info' cannot be stored as a value, because 'Detail' leads to 'Item', which is stored as an entity; mark 'Detail' with [OrmEntity], or take 'Item' out of it");
    }

    [Fact(DisplayName = displayPrefix + "Should show the pointer type when a property has no restorable values")]
    public void Generate_WithPointer_ShouldNameTheType()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public unsafe partial class Item
            {
                public int* Address { get; set; }
            }
            """;
        var compilation = Compile(source);

        CreateDriver().RunGeneratorsAndUpdateCompilation(compilation.WithOptions(compilation.Options.WithAllowUnsafe(true)),
            out var output, out var diagnostics);

        output.GetDiagnostics().ShouldBeEmpty();
        Check(diagnostics.Single(), source, "Address", "COHORM0004",
            "'Item.Address' cannot be stored, because 'int*' has no property that can be read and set again; give its properties init setters, or give it casts to and from the type to store, such as string; what another generator writes in this project cannot be seen here");
    }

    [Fact(DisplayName = displayPrefix + "Should suggest marking the value object containing a collection of entities")]
    public void Generate_WithNestedEntityArray_ShouldNameTheValueObject()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public record Details(Item[] Children);
            [OrmEntity] public partial record Item(Details Info);
            """;

        var run = Run(source);

        Check(run.Diagnostics.Single(), source, "Info", "COHORM0003",
            "'Item.Info' cannot be stored as a value, because 'Details' leads to 'Item', which is stored as an entity; mark 'Details' with [OrmEntity], or take 'Item' out of it");
    }

    [Fact(DisplayName = displayPrefix + "Should warn for an unresolved type restored by a constructor and skip unreadable properties")]
    public void Generate_WithUnresolvedTypeInValueObject_ShouldLocateTheMember()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public class Detail
            {
                public Missing Content { get; }
                public Detail(Missing content) => Content = content;
                public Missing? Computed => null;
                public Missing? Hidden { private get; set; }
            }

            [OrmEntity] public partial record Item(Detail Info);
            """;

        var run = Run(source);

        Check(run.Result.Diagnostics.Single(), source, "Content", "COHORM0007",
            "'Item.Info.Content' is left out, because this project cannot see its type; list its model when it is an entity to generate, "
            + "reference its assembly, or move the type to a referenced project when another generator writes it here",
            DiagnosticSeverity.Warning);
    }

    [Fact(DisplayName = displayPrefix + "Should report an empty value even when its computed property has an unresolved type")]
    public void Generate_WithUnresolvedComputedProperty_ShouldRefuseTheEmptyValue()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public class Detail { public Missing? Computed => null; }

            [OrmEntity] public partial class Item
            {
                public Detail? Info { get; set; }
            }
            """;

        var run = Run(source);

        Check(run.Result.Diagnostics.Single(), source, "Info", "COHORM0004",
            "'Item.Info' cannot be stored, because 'Detail' has no property that can be read and set again; give its properties init setters, or give it casts to and from the type to store, such as string; what another generator writes in this project cannot be seen here");
    }

    [Fact(DisplayName = displayPrefix + "Should warn at the entity for an unreferenced dependency of an inherited property")]
    public void Generate_WithMissingDependency_ShouldLocateTheEntity()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Item : Document { }
            """;
        var dependency = Compile("public class Detail { }", "Dependency");
        var domain = Compile("public class Document { public System.Collections.Generic.List<Detail>? Parts { get; set; } }", "Domain")
            .AddReferences(MetadataReference.CreateFromImage(Emit(dependency)));

        var run = Run(source, reference: MetadataReference.CreateFromImage(Emit(domain)));

        Check(run.Diagnostics.Single(), source, "Item", "COHORM0007",
            "'Item.Parts' is left out, because this project cannot see its type; list its model when it is an entity to generate, "
            + "reference its assembly, or move the type to a referenced project when another generator writes it here",
            DiagnosticSeverity.Warning);
    }

    [Theory(DisplayName = displayPrefix + "Should suggest a constructor on the class being read when a referenced constructor is hidden")]
    [InlineData("private")]
    [InlineData("internal")]
    public void Generate_WithHiddenConstructor_ShouldNameTheDerivedValueObject(string accessibility)
    {
        string domain = $$"""
            public class Label
            {
                public string? Text { get; }
            }

            public class Detail : Label
            {
                public Detail() { }
                {{accessibility}} Detail(string text) { }
                public int Id { get; set; }
            }
            """;
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial record Item(Detail Info);
            """;
        var assembly = Compile(domain, "Domain");

        var run = Run(source, "Item", assembly.ToMetadataReference());

        CheckWarning(run.Diagnostics.Single(), source, "Item", "Info.Text", "Label", "Detail");
        Probe(run.Output, Emit(assembly)).Properties.ShouldBe(["Info: Int32"]);
    }

    /// <summary>
    /// An object is created once, so values that only different constructors take cannot all come back.
    /// </summary>
    /// <param name="members">The constructors and properties of the entity.</param>
    /// <param name="reason">What is missing, and how to add it.</param>
    [Theory(DisplayName = displayPrefix + "Should ask for one constructor that takes every value without a setter")]
    [InlineData("public Item(int id) => Id = id; public Item(string name) => Name = name; public int Id { get; } public string? Name { get; }",
        "takes 'Id' and 'Name' and otherwise only its properties; add one, which can be private, or give them an init setter")]
    [InlineData("public Item(int id, System.IServiceProvider services) => Id = id; public int Id { get; } public string? Name { get; set; }",
        "takes 'Id' and otherwise only its properties; add one, which can be private, or give 'Id' an init setter")]
    [InlineData("public Item(System.IServiceProvider services) { } public int Id { get; set; }",
        "takes only its properties; add one, which can be private")]
    [InlineData("public Item(int days) => _days = days; public Item(long hours) => _days = hours / 24; private readonly long _days; "
        + "public int Days => (int)_days; public long Hours => _days * 24;",
        "takes 'Days' and 'Hours' and otherwise only its properties; add one, which can be private, or give them an init setter")]
    public void Generate_WithoutWayBack_ShouldNameTheValues(string members, string reason)
    {
        string source = $$"""
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Item { {{members}} }
            """;

        var run = Run(source);

        Check(run.Diagnostics.Single(), source, "Item", "COHORM0011",
            $"'Item' cannot be created from its stored values, because it has no constructor that {reason}");
    }

    [Theory(DisplayName = displayPrefix + "Should ask for a constructor of a value object where its author can add it")]
    [InlineData(false, "add one, which can be private")]
    [InlineData(true, "add a public one")]
    public void Generate_WithValueObjectWithoutWayBack_ShouldExplainWhere(bool external, string advice)
    {
        const string domain = "public class Detail { public Detail(int id) => Id = id; public Detail(string name) => Name = name; public int Id { get; } public string? Name { get; } }";
        const string entity = "[Assimalign.Cohesion.Orm.OrmEntity] public partial class Item { public Detail? Info { get; set; } public int Rank { get; set; } }";

        var run = external ? Run(entity, reference: MetadataReference.CreateFromImage(Emit(Compile(domain, "Domain"))))
            : Run(entity + domain);

        Check(run.Diagnostics.Single(), entity, "Info", "COHORM0004", "'Item.Info' cannot be stored, because 'Detail' has no constructor that takes 'Id' and 'Name' "
            + $"and otherwise only its properties; {advice}, or give them an init setter");
    }

    [Fact(DisplayName = displayPrefix + "Should report the exact tree even when two files have no path")]
    public void Generate_WithUnnamedTrees_ShouldKeepTheLocation()
    {
        var marked = Parse("using Assimalign.Cohesion.Orm; [OrmEntity] public partial record Item(Empty Nothing);", "");
        var compilation = Compile("public class Empty { }").AddSyntaxTrees(Parse("", ""), marked);

        var run = CreateDriver().RunGenerators(compilation).GetRunResult().Results.Single();

        run.Diagnostics.Single().Id.ShouldBe("COHORM0004");
        run.Diagnostics.Single().Location.SourceTree.ShouldBeSameAs(marked);
        run.GeneratedSources.Single().HintName.ShouldBe("Item.g.cs");
    }

    [Fact(DisplayName = displayPrefix + "Should leave a type inside an extension block to the compiler")]
    public void Generate_WithClassInExtensionBlock_ShouldKeepOtherEntities()
    {
        var run = Run("""
            using Assimalign.Cohesion.Orm;
            [OrmEntity] public partial class Item { }
            public static class Extensions
            {
                extension(string text)
                {
                    [OrmEntity] public partial class Invalid { }
                }
            }
            """);

        run.Result.Diagnostics.ShouldBeEmpty();
        run.Result.GeneratedSources.Single().HintName.ShouldBe("Item.g.cs");
        run.Output.GetDiagnostics().ShouldContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = displayPrefix + "Should report each property of a marked base only once")]
    public void Generate_WithMarkedDescendants_ShouldReportOnlyTheDeclaringEntity()
    {
        var run = Run("""
            using Assimalign.Cohesion.Orm;
            public class Empty { }
            [OrmEntity] public partial class User
            {
                public User[]? Entries { get; set; }
                public Empty? Value { get; set; }
                public Unknown? Other { get; set; }
                public User? Owner { get; set; }
            }
            [OrmEntity] public partial class Staff : User { public new int Owner { get; set; } }
            [OrmEntity] public partial class Admin : Staff { }
            """);

        var diagnostics = run.Result.Diagnostics.OrderBy(d => d.Id).ToArray();
        diagnostics.Select(d => d.Id).ShouldBe(["COHORM0003", "COHORM0004", "COHORM0007", "COHORM0010"]);
        diagnostics[0].GetMessage().ShouldStartWith("'User.Entries'");
        diagnostics[1].GetMessage().ShouldStartWith("'User.Value'");
        diagnostics[2].GetMessage().ShouldStartWith("'User.Other'");
        diagnostics[3].GetMessage().ShouldBe("'Staff.Owner' hides 'User.Owner', so one object would have two values under one name; remove one of them, or override it");
        run.Output.GetDiagnostics().Single().Id.ShouldBe("CS0246");
    }

    [Fact(DisplayName = displayPrefix + "Should check the constructor of each marked class for a property of a referenced base")]
    public void Generate_WithDifferentConstructors_ShouldWarnOnlyOnTheDerivedClass()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;
            [OrmEntity] public partial class User : Document { public User(int id) { } }
            [OrmEntity] public partial class Staff : User { public Staff() : base(1) { } }
            """;
        var reference = MetadataReference.CreateFromImage(Emit(Compile(document, "Domain")));

        var run = Run(source, reference: reference);

        CheckWarning(run.Diagnostics.Single(), source, "Staff", "Id", "Document");
    }

    private static void CheckWarning(Diagnostic diagnostic, string source, string entity, string path, string declaringType, string? owner = null)
        => Check(diagnostic, source, entity, "COHORM0005",
            $"'{entity}.{path}' is not stored, because '{declaringType}' has no setter for it that this project can see; give it an init setter, or give '{owner ?? entity}' a constructor parameter named after it",
            DiagnosticSeverity.Warning);

    private static void Check(Diagnostic diagnostic, string source, string identifier, string id, string message,
        DiagnosticSeverity severity = DiagnosticSeverity.Error)
    {
        diagnostic.Id.ShouldBe(id);
        diagnostic.Descriptor.Category.ShouldBe("Orm");
        diagnostic.Severity.ShouldBe(severity);
        diagnostic.Location.IsInSource.ShouldBeTrue();
        diagnostic.GetMessage().ShouldBe(message);
        var span = new TextSpan(source.IndexOf(identifier, StringComparison.Ordinal), identifier.Length);
        diagnostic.Location.SourceSpan.ShouldBe(span);
        var location = diagnostic.Location.GetLineSpan();
        location.Path.ShouldBe("Entities.cs");
        location.Span.ShouldBe(SourceText.From(source).Lines.GetLinePositionSpan(span));
    }
}
