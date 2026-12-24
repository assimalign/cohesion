using System.Linq;

using Microsoft.CodeAnalysis;
using Shouldly;
using Xunit;

using static Assimalign.Cohesion.SourceGeneration.Orm.Tests.EntityGeneratorHarness;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Tests;

/// <summary>
/// Verifies the model a database reads through the generated static members.
/// </summary>
public sealed class EntityPropertyTests
{
    private const string displayPrefix = "Cohesion Test [SourceGeneration.Orm] - Generate: ";

    [Fact(DisplayName = displayPrefix + "Should report hidden values and retain the order of the base properties")]
    public void Generate_WithOverridesAndHiddenProperties_ShouldReportHiding()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public class Base
            {
                public string? Title { get; init; }
                public virtual object Code => "";
                public int Number { get; set; }
                public Item? Parent { get; set; }
                public string? Children { get; set; }
            }

            public class Middle : Base
            {
                public int Rank { get; set; }
                public new long Number { get; set; }
                public Item? Owner { get; set; }
            }

            [OrmEntity]
            public partial class Item : Middle
            {
                public Item(string code) => Code = code;

                public int Last { get; init; }
                public new System.Collections.Generic.List<Item>? Children { get; init; }
                public override string Code { get; }
                public new int Parent { get; set; }
            }
            """;

        var run = Run(source, "Item");
        run.Diagnostics.Select(diagnostic => diagnostic.Id).ShouldBe(["COHORM0010", "COHORM0010", "COHORM0010"]);
        var (navigations, properties) = Probe(run.Output);

        navigations.ShouldBe(["Children", "Owner"]);
        properties.ShouldBe(["Title: String?", "Code: String", "Number: Int64", "Parent: Int32", "Rank: Int32", "Last: Int32"]);
    }

    [Fact(DisplayName = displayPrefix + "Should accept any setter or a matching parameter of a local constructor")]
    public void Generate_WithMixedAccessors_ShouldStoreOnlyRestorableProperties()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public class Parent
            {
                public int Inherited { get; }
            }

            [OrmEntity]
            public partial class Item : Parent
            {
                private Item(int inherited, int cOdE, int hidden) => (Code, Hidden) = (cOdE, hidden);

                public Item(int inherited, int cOdE, long wrongType, string other, ref int counter) => Code = cOdE;

                public int InSource { get; private set; }
                public string? Optional { get; protected init; }
                public int Code { get; }
                public int WrongType { get; }
                public int Counter { get; }
                public int Hidden { get; }
                public string Computed => Code.ToString();
                public int Unreadable { private get; set; }
                public int WriteOnly { set { } }
                public int this[int i] { get => i; set { } }
                public static int Shared { get; set; }
                internal int Internal { get; set; }
                private Item? ParentItem { get; set; }
            }
            """;

        var (navigations, properties) = Run(source, "Item").Read();

        navigations.ShouldBeEmpty();
        properties.ShouldBe(["Inherited: Int32", "InSource: Int32", "Optional: String?", "Code: Int32", "Hidden: Int32"]);
    }

    [Fact(DisplayName = displayPrefix + "Should read the nullability of each type argument")]
    public void Generate_WithRanges_ShouldReadTheNullabilityOfEachTypeArgument()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public record Money(decimal Amount, string Currency);
            public record Range<T>(T From, T To);

            [OrmEntity]
            public partial record Prices(Range<Money> Retail, Range<Money?> Promo, Range<Money>? Wholesale);
            """;

        var result = Run(source, "Prices").Read();

        result.Properties.ShouldBe(
        [
            "Retail.From.Amount: Decimal", "Retail.From.Currency: String",
            "Retail.To.Amount: Decimal", "Retail.To.Currency: String",
            "Promo.From.Amount: Decimal?", "Promo.From.Currency: String?",
            "Promo.To.Amount: Decimal?", "Promo.To.Currency: String?",
            "Wholesale.From.Amount: Decimal?", "Wholesale.From.Currency: String?",
            "Wholesale.To.Amount: Decimal?", "Wholesale.To.Currency: String?"
        ]);
    }

    [Fact(DisplayName = displayPrefix + "Should collapse nested single members and keep nullability from any step")]
    public void Generate_WithNestedWrappers_ShouldUseTheOuterPathAndInnermostType()
    {
        const string source = """
            using System;

            using Assimalign.Cohesion.Orm;

            public readonly record struct Id(Guid Value);
            public readonly record struct Handle<T>(T Content);
            public record Code(string? Text)
            {
                public int Length => Text?.Length ?? 0;
            }
            public record Detail(Id Number, Handle<Code> Label);

            [OrmEntity]
            public partial record Item(Handle<Handle<Id>> Key, Handle<Id>? Optional, Handle<Id?> Missing, Detail Info);
            """;

        var result = Run(source, "Item").Read();

        result.Properties.ShouldBe(["Key: Guid", "Optional: Guid?", "Missing: Guid?", "Info.Number: Guid", "Info.Label: String?"]);
    }

    [Fact(DisplayName = displayPrefix + "Should store scalars as their runtime types and a list of them as an array")]
    public void Generate_WithSingleValues_ShouldKeepEachValueWhole()
    {
        const string source = """
            using System;
            using System.Collections.Generic;

            using Assimalign.Cohesion.Orm;

            namespace Shop;

            public enum Status { Active }
            public sealed class Codes : List<int> { }
            public class Group<T>
            {
                public class Pairs<U> : List<(T, U)> { }
            }

            [OrmEntity]
            public partial record Item(Status Current, Status? Previous, Nullable<DateTimeOffset> PaidAt,
                string?[] Words, byte[]? Bytes, List<string?>? Labels, Codes Values,
                (int Id, string? Name) Pair, dynamic Data, dynamic? Extra,
                System.Text.StringBuilder Text, Dictionary<int, string> Index, Group<int>.Pairs<string> Pairs);
            """;

        var result = Run(source, "Shop.Item").Read();

        result.Properties.ShouldBe(
        [
            "Current: Status", "Previous: Status?", "PaidAt: DateTimeOffset?", "Words: String[]", "Bytes: Byte[]?",
            "Labels: String[]?", "Values: Codes", "Pair: ValueTuple`2", "Data: Object", "Extra: Object?",
            "Text: StringBuilder", "Index: Dictionary`2", "Pairs: Pairs`1"
        ]);
    }

    [Fact(DisplayName = displayPrefix + "Should unwrap four occurrences of the same generic definition")]
    public void Generate_WithFourNestedBoxes_ShouldKeepTheInnermostValue()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public record Box<T>(T Content);

            [OrmEntity] public partial record Item(Box<Box<Box<Box<int>>>> Number);
            """;

        var result = Run(source, "Item").Read();

        result.Properties.ShouldBe(["Number: Int32"]);
    }

    [Fact(DisplayName = displayPrefix + "Should treat references in oblivious code as optional")]
    public void Generate_WithNullableDisabled_ShouldRequireOnlyValueTypes()
    {
        const string source = """
            #nullable disable
            using Assimalign.Cohesion.Orm;

            public record Details(int Id, string Name);

            [OrmEntity]
            public partial record Item(int Count, string Title, int? Amount, Details Data);
            """;

        var result = Run(source, "Item").Read();

        result.Properties.ShouldBe(["Count: Int32", "Title: String?", "Amount: Int32?", "Data.Id: Int32?", "Data.Name: String?"]);
    }

    [Fact(DisplayName = displayPrefix + "Should recognize a list and a type of .NET by their namespace")]
    public void Generate_WithSimilarNames_ShouldReadOrdinaryValueObjects()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            namespace Systematic;

            public record Reference<T>(T Content);
            public record List<T>(int Count);

            [OrmEntity]
            public partial record Item(Reference<int> Id, List<Item> Names);
            """;

        var (navigations, properties) = Run(source, "Systematic.Item").Read();

        navigations.ShouldBeEmpty();
        properties.ShouldBe(["Id: Int32", "Names: Int32"]);
    }

    [Theory(DisplayName = displayPrefix + "Should read a base class and a value object from full and reference assemblies")]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_WithExternalTypes_ShouldPreserveThePublicModel(bool referenceAssembly)
    {
        const string domain = """
            namespace Domain;

            public class User
            {
                public int Id { get; init; }
                public Name FullName { get; set; } = new("");
                public int HiddenSetter { get; private set; }
            }

            public class Name
            {
                public Name(string surname) => Surname = surname;

                public string Surname { get; private set; }
                public string? GivenName { get; init; }
            }
            """;
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity]
            public partial class UserEntity : Domain.User
            {
                public bool Enabled { get; set; }
            }
            """;
        var assembly = Compile(domain, "Domain");
        byte[] implementation = Emit(assembly);
        byte[] reference = referenceAssembly ? Emit(assembly, referenceAssembly: true) : implementation;

        var run = Run(source, "UserEntity", MetadataReference.CreateFromImage(reference));

        var warning = run.Diagnostics.Single();
        warning.Id.ShouldBe("COHORM0005");
        warning.GetMessage().ShouldBe("'UserEntity.HiddenSetter' is not stored, because 'User' has no setter for it that this project can see; give it an init setter, or give 'UserEntity' a constructor parameter named after it");
        Probe(run.Output, implementation).Properties.ShouldBe(["Id: Int32", "FullName.Surname: String", "FullName.GivenName: String?", "Enabled: Boolean"]);
    }

    [Theory(DisplayName = displayPrefix + "Should accept each supported collection of marked entities")]
    [InlineData("List")]
    [InlineData("IList")]
    [InlineData("ICollection")]
    [InlineData("IReadOnlyList")]
    [InlineData("IReadOnlyCollection")]
    [InlineData("IEnumerable")]
    public void Generate_WithEntityList_ShouldDescribeTheNavigation(string collection)
    {
        string source = $$"""
            using System.Collections.Generic;
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Item
            {
                public {{collection}}<Item?>? Children { get; set; }
                public {{collection}}<Item> Others { get; init; } = [];
                public Item? Parent { get; private set; }
                public Item Owner { get; internal set; } = null!;
                public Item? Unreadable { private get; set; }
                public Item? Computed => Parent;
                public static Item? Shared { get; set; }
                public Item? this[int index] => null;
            }
            """;

        var result = Run(source, "Item").Read();

        result.Navigations.ShouldBe(["Children", "Others", "Parent", "Owner"]);
        result.Properties.ShouldBeEmpty();
    }

    [Fact(DisplayName = displayPrefix + "Should ignore computed entity properties of value objects")]
    public void Generate_WithComputedReference_ShouldKeepTheOtherValues()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public record Detail(string Code)
            {
                public Item? Parent => null;
                public Item? Other { get; }
                public Item? Hidden { private get; set; }
            }

            [OrmEntity] public partial record Item(Detail Info);
            """;

        var result = Run(source, "Item").Read();

        result.Properties.ShouldBe(["Info: String"]);
        result.Navigations.ShouldBeEmpty();
    }

    [Fact(DisplayName = displayPrefix + "Should keep inherited accessors when an override supplies only one")]
    public void Generate_WithPartialOverrides_ShouldKeepValuesAndRelationships()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public class Base
            {
                public virtual int Number { get; set; }
                public virtual Item? Parent { get; set; }
                public virtual string? Code { get; set; }
            }

            [OrmEntity] public partial class Item : Base
            {
                public override int Number => base.Number;
                public override Item? Parent => base.Parent;
                public override string? Code { set => base.Code = value; }
            }
            """;

        var result = Run(source, "Item").Read();

        result.Properties.ShouldBe(["Number: Int32", "Code: String?"]);
        result.Navigations.ShouldBe(["Parent"]);
    }

    [Theory(DisplayName = displayPrefix + "Should accept a read-only constructor argument")]
    [InlineData("in")]
    [InlineData("ref readonly")]
    public void Generate_WithReadOnlyArgument_ShouldStoreTheValue(string modifier)
    {
        string source = $$"""
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Item
            {
                public Item({{modifier}} int id) => Id = id;
                public int Id { get; }
            }
            """;

        Run(source, "Item").Read().Properties.ShouldBe(["Id: Int32"]);
    }

    [Theory(DisplayName = displayPrefix + "Should read internal constructors and setters exposed to a friend assembly")]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_WithFriendAssembly_ShouldSeeInternalMembers(bool referenceAssembly)
    {
        const string domain = """
            using Assimalign.Cohesion.Orm;

            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Consumer")]

            [OrmEntity] public partial class User { }

            public class Document
            {
                public User? Owner { get; internal set; }
                public int Id { get; internal set; }
                public Name? Label { get; set; }
            }

            public class Name
            {
                protected internal Name(string text) => Text = text;
                public string Text { get; }
            }
            """;
        const string source = """
            using Assimalign.Cohesion.Orm;

            [OrmEntity] public partial class Item : Document { }
            """;
        var assembly = Compile(domain, "Domain");
        var reference = MetadataReference.CreateFromImage(Emit(assembly, referenceAssembly));

        var result = Run(source, "Item", reference).Read(Emit(assembly));

        result.Properties.ShouldBe(["Id: Int32", "Label: String?"]);
        result.Navigations.ShouldBe(["Owner"]);
    }

    [Fact(DisplayName = displayPrefix + "Should store collections of typed identifiers as arrays of the values inside")]
    public void Generate_WithTypedIdentifiers_ShouldIgnoreTheEntityTypeArgument()
    {
        const string source = """
            using System.Collections.Generic;
            using Assimalign.Cohesion.Orm;

            public readonly record struct Id<T>(System.Guid Value);
            [OrmEntity] public partial record Item(List<Id<Item>> List, Id<Item>[] Array, Dictionary<Id<Item>, string> Index);
            """;

        var result = Run(source, "Item").Read();

        result.Navigations.ShouldBeEmpty();
        result.Properties.ShouldBe(["List: Guid[]", "Array: Guid[]", "Index: Dictionary`2"]);
    }

    /// <summary>
    /// Interfaces cannot declare conversions to and from their stored representation.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should refuse an interface whose values cannot be restored")]
    public void Generate_WithInterfaceValue_ShouldSuggestAClassOrStruct()
    {
        const string source = """
            using Assimalign.Cohesion.Orm;

            public interface ICode { int Number { get; set; } }
            public interface ILabel : ICode { string Title { get; init; } }
            [OrmEntity] public partial record Item(ILabel Label);
            """;

        var run = Run(source, "Item");

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0004");
        diagnostic.GetMessage().ShouldBe("'Item.Label' cannot be stored, because 'ILabel' is an interface, so its values cannot be restored; declare the property as a class or struct");
        Probe(run.Output).Properties.ShouldBeEmpty();
    }
}
