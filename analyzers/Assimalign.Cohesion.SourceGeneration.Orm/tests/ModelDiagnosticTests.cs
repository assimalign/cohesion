using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;
using Shouldly;
using Xunit;

using static Assimalign.Cohesion.SourceGeneration.Orm.Tests.EntityGeneratorHarness;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Tests;

/// <summary>
/// Checks the advice and source location the application gets when a model cannot be copied.
/// </summary>
public sealed class ModelDiagnosticTests
{
    private const string displayPrefix = "Cohesion Test [SourceGeneration.Orm] - Generate: ";
    private const string import = "using Assimalign.Cohesion.Orm;\n";

    [Theory(DisplayName = displayPrefix + "Should identify the invalid model at its mark without further errors")]
    [MemberData(nameof(InvalidModels))]
    public void Generate_WithInvalidModel_ShouldExplainTheReason(string source, string model, string mark, string reason)
    {
        var run = Run(import + source);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0008");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldBe($"'{model}' gives no entity, because {reason}");
        diagnostic.Location.SourceSpan.Start.ShouldBe((import + source).LastIndexOf(mark, System.StringComparison.Ordinal));
        diagnostic.Location.SourceSpan.Length.ShouldBe(mark.Length);
        Emit(run.Output);
    }

    /// <summary>
    /// Supplies model and entity declarations that leave the generator without a valid conversion.
    /// </summary>
    /// <returns>The application source, rejected model, attribute and advice.</returns>
    public static IEnumerable<object[]> InvalidModels()
    {
        const string invalid = "; name a non-generic model class with [OrmEntity(typeof(User))]";
        const string note = "[assembly: OrmEntity(typeof(Note))] ";
        const string mark = "OrmEntity(typeof(Note))";
        const string user = "[assembly: OrmEntity(typeof(User))] ";
        const string own = "namespace Consumer { public partial class NoteEntity ";
        const string alreadyDerived = "'NoteEntity' derives from it already; remove that base class, or mark 'NoteEntity' with [OrmEntity] alone and do not list the model";
        const string ownCast = ", or write the cast in a partial class without following it back to the same object";
        const string cycle = " can lead back to the same object and cannot be set after it is created; give it set" + ownCast;

        yield return ["[assembly: OrmEntity]", "Consumer", "OrmEntity", "an assembly has to name the model, as in [assembly: OrmEntity(typeof(User))]"];
        yield return [note + "internal class Note { } " + own + "{ } }", "Note", mark,
            "'NoteEntity' is public and its conversions would expose a nonpublic model; make 'NoteEntity' internal or the model public"];
        yield return [note + "public struct Note { }", "Note", mark, "it is not a class" + invalid];
        yield return [note + "public static class Note { }", "Note", mark, "it is static" + invalid];
        yield return [note + "file class Note { }", "Note", mark,
            "it is file-local; make it internal so the generated entity can use it"];
        yield return ["[assembly: OrmEntity(typeof(Outer.Note))] file class Outer { public class Note { } }",
            "Outer.Note", "OrmEntity(typeof(Outer.Note))", "'Outer' is file-local; make it internal so the generated entity can use it"];
        yield return ["[assembly: OrmEntity(typeof(Note<>))] public class Note<T> { }", "Note<>", "OrmEntity(typeof(Note<>))", "it is generic" + invalid];
        yield return ["[assembly: OrmEntity(typeof(string))]", "string", "OrmEntity(typeof(string))", "it is a type of .NET" + invalid];
        yield return [note + "[OrmEntity] public partial class Note { }", "Note", mark, "it is an entity itself" + invalid];
        yield return [note + note + "public class Note { }", "Note", mark, "it is listed twice; keep either this mark or the one for 'NoteEntity'"];
        yield return ["""
            [OrmEntity(typeof(User)), OrmEntity(typeof(Note))]
            public partial class Row { }
            public class User { }
            public class Note { }
            """, "Note", mark, "'Row' names two models; keep one model on the class and give the other a class of its own"];
        yield return [note + "public class Note { } [OrmEntity] public partial class NoteEntity : Note { }", "Note", mark, alreadyDerived];
        yield return ["public class Note { } [OrmEntity(typeof(Note))] public partial class NoteEntity : Note { }", "Note", mark, alreadyDerived];
        yield return [note + "public class Note { } namespace Consumer { public enum NoteEntity { A } }", "Note", mark,
            "'Consumer.NoteEntity' has the name of its entity and is not a class; choose another name with [OrmEntity(typeof(Note))] on a partial class"];
        yield return ["""
            [assembly: OrmEntity(typeof(Users.User))]
            namespace Users { public class User { public string? UserEntity { get; set; } } }
            """, "Users.User", "OrmEntity(typeof(Users.User))",
            "'User.UserEntity' has the name of its entity; choose another name with [OrmEntity(typeof(Users.User))] on a partial class"];
        yield return ["""
            public record AddressModel(string Address);
            [OrmEntity(typeof(AddressModel))] public partial class Address { }
            """, "AddressModel", "OrmEntity(typeof(AddressModel))",
            "'AddressModel.Address' has the name of its entity; choose another name with [OrmEntity(typeof(AddressModel))] on a partial class"];
        yield return ["""
            [assembly: OrmEntity(typeof(A.User))]
            [assembly: OrmEntity(typeof(B.User))]
            namespace A { public class User { } }
            namespace B { public class User { } }
            """, "B.User", "OrmEntity(typeof(B.User))",
            "'A.User' already has the entity 'UserEntity'; choose another name with [OrmEntity(typeof(B.User))] on a partial class"];
        yield return [note + """
            public class Base { public int Id { get; set; } }
            public class Note : Base { public new int Id { get; set; } }
            """, "Note", mark,
            "'Note.Id' hides 'Base.Id', so one object would have two values under one name; remove one of them, or override it"];
        yield return [note + "public class Note { public required int Id; }", "Note", mark,
            "'Note.Id' is required and is not a public property with a getter; make it one, or write the cast to the model in a partial class"];
        yield return [note + "public class Note { public required string Secret { private get; set; } }", "Note", mark,
            "'Note.Secret' is required and is not a public property with a getter; make it one, or write the cast to the model in a partial class"];
        yield return [user + """
            [assembly: OrmEntity(typeof(Admin))]
            public class User { }
            public class Admin : User { }
            namespace Consumer { public sealed partial class UserEntity { } }
            """, "Admin", "OrmEntity(typeof(Admin))",
            "'AdminEntity' has to derive from 'UserEntity', which is sealed; remove sealed from 'UserEntity'"];
        foreach (string first in new[] { "Shop.Data", "Consumer" })
        {
            yield return [$$"""
                [assembly: OrmEntity(typeof(Shop.Models.User))]
                namespace Shop.Models { public class User { } }
                namespace {{first}} { partial class UserEntity { } }
                namespace Shop.Web { partial class UserEntity { } }
                """, "Shop.Models.User", "OrmEntity(typeof(Shop.Models.User))",
                $"'{first}.UserEntity' and 'Shop.Web.UserEntity' both have the name of its entity; "
                    + "mark one of them with [OrmEntity(typeof(Shop.Models.User))] instead of the assembly"];
        }

        yield return [note + "public class Empty { } public class Note { private Note() { } public Empty? Nothing { get; set; } }", "Note", mark,
            "'Note' has no constructor that this project can call with its properties; give it one, or write the cast to the model in a partial class"];
        yield return [note + "public class Note { public Note(int missing) { } }", "Note", mark,
            "'Note' has no constructor that this project can call with its properties; give it one, or write the cast to the model in a partial class"];
        yield return [user + note + "public class User { } public class Note { public User[] Authors { get; } = []; }", "Note", mark,
            "'Note.Authors' leads to 'UserEntity' and cannot be set; give it set or init, or write the cast to the model in a partial class"];
        yield return [note + """
            public class User { }
            public class Person : User { }
            [OrmEntity] public partial class PersonEntity : Person { }
            public record Note(User Owner);
            namespace Consumer
            {
                public partial class NoteEntity
                {
                    public PersonEntity? Owner { get; set; }
                    public static implicit operator Note(NoteEntity entity) => new(entity.Owner ?? new PersonEntity());
                }
            }
            """, "Note", mark,
            "'Note.Owner' leads to 'User', which 'PersonEntity' derives from; declare [OrmEntity(typeof(User))] partial class PersonEntity instead, or declare the property and both casts in a partial class"];
        yield return [note + "public class Note { } " + own + "{ public NoteEntity(int id) { } } }", "Note", mark,
            "'NoteEntity' has no constructor without parameters; give it one, or write the cast to the entity in a partial class"];
        yield return [note + "public class Note { } " + own + "{ public required int Extra { get; init; } } }", "Note", mark,
            "'NoteEntity.Extra' is required and the model cannot supply it; write the cast to the entity in a partial class"];
        yield return [note + "public record Note(int Id); " + own + "{ public string Id { get; set; } = \"\"; } }", "Note", mark,
            "'NoteEntity.Id' is 'string' and 'Note.Id' is 'int'; give them implicit conversions or write the casts in a partial class"];
        yield return [note + "public record Note(string? Text); " + own + "{ public string? Text { set { } } } }", "Note", mark,
            "the cast to the model cannot read 'NoteEntity.Text'; give it a getter, or write the cast to the model in a partial class"];
        yield return [note + """
            public class User { }
            public record Note(User Author);
            public partial class Rows
            {
                [OrmEntity(typeof(User))]
                private partial class UserEntity { }
            }
            """, "Note", mark,
            "'Note.Author' leads to 'UserEntity', which can only be seen inside 'Rows'; make 'UserEntity' internal"];
        yield return [note + "public class Note { public Note? Next { get; init; } }", "Note", mark, "'Note.Next'" + cycle];
        yield return [note + "public class Note { public Note? Next { get; set; } } " + own + "{ public NoteEntity? Next { get; init; } } }", "Note", mark, "'NoteEntity.Next'" + cycle];
        yield return [note + "public class Note { public Note(Note next) => Next = next; public Note Next { get; set; } }", "Note", mark,
            "'Note.Next' can lead back to the same object, but the constructor needs it first; let it accept null" + ownCast];
        yield return [note + "public abstract class Note { } [OrmEntity] public partial class Guest : Consumer.NoteEntity { }", "Note", mark,
            "'Note' is abstract and no listed model derives from it; list a concrete model that derives from it"];
        yield return [note + "public class Note { } namespace Consumer { public abstract partial class NoteEntity { } }", "Note", mark,
            "'NoteEntity' is abstract and no listed model derives from 'Note'; remove abstract, or list a model that derives from it"];
        yield return [user + note + "public class User { } public class Note : User { } public class Other { } " + own + ": Other { } }",
            "Note", mark, "'NoteEntity' has another base class; let it derive from 'UserEntity'"];
        yield return [user + note + """
            public abstract class User { }
            public class Note : User { }
            [OrmEntity] public partial class Guest : Consumer.UserEntity { }
            """, "Guest", "OrmEntity", "'UserEntity' is abstract; name the model of 'Guest' with [OrmEntity(typeof(GuestModel))]"];
    }

    /// <summary>
    /// The declaring class distinguishes two required members that would otherwise produce identical diagnostics.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should identify each model whose required field cannot be set")]
    public void Generate_WithRequiredFieldsOfOneName_ShouldReportBothModels()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Note))]
            public class User { public required int Id; }
            public class Note { public required int Id; }
            """);

        run.Diagnostics.Select(diagnostic => diagnostic.Id).ShouldBe(["COHORM0008", "COHORM0008"]);
        run.Diagnostics.Select(diagnostic => diagnostic.GetMessage()).ShouldBe(new[] { "Note", "User" }.Select(model =>
            $"'{model}' gives no entity, because '{model}.Id' is required and is not a public property with a getter; "
            + "make it one, or write the cast to the model in a partial class"));
        Emit(run.Output);
    }

    [Theory(DisplayName = displayPrefix + "Should identify an application member that blocks a property")]
    [InlineData("public int Id;")]
    [InlineData("public int Id() => 1;")]
    [InlineData("public const int Id = 5;")]
    [InlineData("public static int Id { get; set; }")]
    [InlineData("public event System.Action Id { add { } remove { } }")]
    [InlineData("public class Id { }")]
    public void Generate_WithNonPropertyMember_ShouldIdentifyItsDeclaration(string member)
    {
        foreach (string owner in new[] { "NoteEntity", "Base" })
        {
            string source = import + $$"""
                [assembly: OrmEntity(typeof(Note))]
                public record Note(int Id);
                namespace Consumer
                {
                    public class Base { {{(owner == "Base" ? member : "")}} }
                    public partial class NoteEntity : Base { {{(owner == "Base" ? "" : member)}} }
                }
                """;

            var run = Run(source);

            var diagnostic = run.Diagnostics.Single();
            diagnostic.Id.ShouldBe("COHORM0008");
            diagnostic.GetMessage().ShouldBe($"'Note' gives no entity, because '{owner}.Id' is not a property that can hold 'Note.Id'; give it another name");
            diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("OrmEntity(typeof(Note))");
            run.Result.GeneratedSources.Single().SourceText.ToString().ShouldNotContain("public int Id { get; set; }", Case.Sensitive);
            Emit(run.Output);
        }
    }

    [Fact(DisplayName = displayPrefix + "Should leave a duplicate property on one class to the compiler")]
    public void Generate_WithDuplicateProperty_ShouldReportNoHiding()
    {
        var run = Run("""
            using Assimalign.Cohesion.Orm;
            [OrmEntity] public partial class User
            {
                public int Name { get; set; }
                public string? Name { get; set; }
            }
            """);

        run.Result.Diagnostics.ShouldBeEmpty();
        // Every use of the name is ambiguous, and the generated file reads the property as well.
        run.Diagnostics.Select(d => d.Id).Distinct().ShouldBe(["CS0102", "CS0229"]);
    }

    [Theory(DisplayName = displayPrefix + "Should use an application property for a relationship the model cannot set")]
    [InlineData("{ get; }")]
    [InlineData("=> null;")]
    public void Generate_WithOwnRelationship_ShouldKeepTheEntityProperty(string getter)
    {
        var run = Run($$"""
            using Assimalign.Cohesion.Orm;
            [assembly: OrmEntity(typeof(Post))]
            [assembly: OrmEntity(typeof(Blog))]
            public record Post(int Id);
            public class Blog { public Post? Latest {{getter}} }
            namespace Consumer { partial class BlogEntity { public PostEntity? Latest { get; set; } } }
            """, "Consumer.BlogEntity");

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0009");
        string prefix = getter.StartsWith("=>") ? "unless it is computed from others, " : "";
        diagnostic.GetMessage().ShouldBe($"'Blog.Latest' is not kept, because the cast to 'Blog' cannot set it; {prefix}give it a setter or init, or give 'Blog' a constructor parameter named after it");
        Probe(run.Output).Navigations.ShouldBe(["Latest"]);
    }

    [Fact(DisplayName = displayPrefix + "Should point to the mark when the application's part takes away the way to create the entity")]
    public void Generate_WithServiceInOwnConstructor_ShouldReportTheMark()
    {
        var run = Run("""
            using Assimalign.Cohesion.Orm;
            [assembly: OrmEntity(typeof(User))]
            public record User(int Id);
            namespace Consumer
            {
                partial class UserEntity
                {
                    public UserEntity(System.IServiceProvider services) { }
                    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(user))]
                    public static implicit operator UserEntity?(User? user) => user is null ? null : new(null!) { Id = user.Id };
                }
            }
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0011");
        diagnostic.GetMessage().ShouldBe("'UserEntity' cannot be created from its stored values, because it has no constructor that takes only its properties; add one, which can be private");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("OrmEntity(typeof(User))");
    }

    [Fact(DisplayName = displayPrefix + "Should leave an unknown model to the compiler")]
    public void Generate_WithUnknownModel_ShouldLeaveOnlyTheCompilerError()
    {
        var run = Run(import + "[assembly: OrmEntity(typeof(Missing))]");

        run.Diagnostics.Single().Id.ShouldBe("CS0246");
        run.Result.GeneratedSources.ShouldBeEmpty();
    }

    [Fact(DisplayName = displayPrefix + "Should explain why an unresolved model property prevents generation")]
    public void Generate_WithUnknownPropertyOnModel_ShouldExplainTheMissingType()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(Note))]
            public record Note(int Id, Missing? Owner);
            """);

        run.Diagnostics.Select(d => d.Id).ShouldBe(["COHORM0008", "CS0246"]);
        run.Diagnostics[0].GetMessage().ShouldBe("'Note' gives no entity, because this project cannot see the type of 'Note.Owner'; reference its assembly, or move the type to a referenced project when another generator writes it here");
        run.Result.GeneratedSources.Single().SourceText.ToString().ShouldContain("public int Id", Case.Sensitive);
    }

    [Fact(DisplayName = displayPrefix + "Should identify a missing assembly even when only the model refers to it")]
    public void Generate_WithMissingModelDependency_ShouldExplainTheMissingType()
    {
        var dependency = Compile("public class Owner { }", "Accounts").ToMetadataReference();
        byte[] domain = Emit(Compile("public class Note { public Owner? Author { get; set; } }", "Domain").AddReferences(dependency));

        var run = Run(import + "[assembly: OrmEntity(typeof(Note))]", reference: MetadataReference.CreateFromImage(domain));

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0008");
        diagnostic.GetMessage().ShouldBe("'Note' gives no entity, because this project cannot see the type of 'Note.Author'; reference its assembly, or move the type to a referenced project when another generator writes it here");
    }

    [Fact(DisplayName = displayPrefix + "Should leave an unknown type on the application property and both casts to the application")]
    public void Generate_WithUnknownPropertyWrittenByHand_ShouldOnlyLeaveItOut()
    {
        var run = Run(import + """
            public class Note { public Missing? Owner { get; set; } }
            [OrmEntity(typeof(Note))]
            public partial class Row
            {
                public Missing? Owner { get; set; }
                public static implicit operator Note(Row row) => new();
                public static implicit operator Row(Note note) => new();
            }
            """);

        run.Result.Diagnostics.Single().Id.ShouldBe("COHORM0007");
        run.Result.Diagnostics.Single().GetMessage().ShouldStartWith("'Row.Owner' is left out");
        run.Output.GetDiagnostics().Select(d => d.Id).ShouldBe(["CS0246", "CS0246"]);
    }

    [Fact(DisplayName = displayPrefix + "Should ignore an unknown type on a purely computed model property")]
    public void Generate_WithUnknownComputedProperty_ShouldLeaveItToTheCompiler()
    {
        var run = Run(import + "[assembly: OrmEntity(typeof(Note))] public record Note(int Id) { public Missing? Other => null; }");

        run.Diagnostics.Single().Id.ShouldBe("CS0246");
        run.Result.GeneratedSources.Single().SourceText.ToString().ShouldNotContain("Missing", Case.Sensitive);
    }

    [Theory(DisplayName = displayPrefix + "Should skip comparisons for an application property with an unresolved type")]
    [InlineData("public class Note { public int Id { get; set; } }")]
    [InlineData("public record Note(int Id);")]
    public void Generate_WithUnknownPropertyOnEntity_ShouldGiveNoReasonOfItsOwn(string model)
    {
        var run = Run(import + model + " [OrmEntity(typeof(Note))] public partial class Row { public Missing? Id { get; set; } }");

        run.Diagnostics.Select(d => d.Id).ShouldBe(["COHORM0007", "CS0246"]);

        var completed = run.Output.AddSyntaxTrees(Parse("""
            #nullable enable
            public record Missing(int Value)
            {
                public static implicit operator int(Missing? value) => value?.Value ?? 0;
                public static implicit operator Missing(int value) => new(value);
            }
            public static class Probe
            {
                public static int Read()
                {
                    Note note = new Row { Id = 42 };
                    Row copy = note;
                    return copy.Id!.Value;
                }
            }
            """, "Missing.g.cs"));
        Execute<int>(completed).ShouldBe(42);
    }

    /// <summary>
    /// A type supplied later cannot determine whether a related entity is public.
    /// </summary>
    /// <param name="type">The property type that depends on the other generator.</param>
    [Theory(DisplayName = displayPrefix + "Should keep related entities public when another generator supplies a property type")]
    [InlineData("OrderNumber")]
    [InlineData("List<OrderNumber>")]
    public void Generate_WithUnknownPropertyType_ShouldKeepTheInversePublic(string type)
    {
        var run = Run(import + $$"""
            using System.Collections.Generic;
            [assembly: OrmEntity(typeof(Order))]
            [assembly: OrmEntity(typeof(User))]
            public class Order { }
            public record User(List<Order>? Orders);
            namespace Consumer
            {
                public partial class OrderEntity { public {{type}}? Number { get; set; } }
            }
            """);

        var warning = run.Result.Diagnostics.Single();
        warning.Id.ShouldBe("COHORM0007");
        warning.Severity.ShouldBe(DiagnosticSeverity.Warning);
        var completed = run.Output.AddSyntaxTrees(Parse("public readonly record struct OrderNumber(int Value);", "OrderNumber.g.cs"));
        completed.GetTypeByMetadataName("Consumer.UserEntity")!.DeclaredAccessibility.ShouldBe(Accessibility.Public);
        Emit(completed);
    }

    [Theory(DisplayName = displayPrefix + "Should validate the application part before generating a class")]
    [InlineData("partial class Row<T>", "COHORM0002")]
    [InlineData("static partial class Row", "COHORM0002")]
    [InlineData("class Row", "COHORM0001")]
    public void Generate_WithUnsupportedApplicationPart_ShouldIdentifyItsDeclaration(string declaration, string id)
    {
        var run = Run(import + $$"""
            public class Note { private Note() { } }
            [OrmEntity(typeof(Note))] public {{declaration}} { }
            """);

        run.Diagnostics.Single().Id.ShouldBe(id);
        run.Result.GeneratedSources.ShouldBeEmpty();
    }

    [Theory(DisplayName = displayPrefix + "Should leave private and protected top-level declarations to the compiler")]
    [InlineData("private")]
    [InlineData("protected")]
    public void Generate_WithInvalidTopLevelAccessibility_ShouldKeepTheOtherEntity(string modifier)
    {
        var run = Run(import + $$"""
            [assembly: OrmEntity(typeof(Note))]
            public record Note(User Owner);
            public class User { }
            [OrmEntity(typeof(User))] {{modifier}} partial class UserEntity { }
            """);

        run.Result.Diagnostics.ShouldBeEmpty();
        run.Output.GetDiagnostics().ShouldContain(d => d.Id == "CS1527");
        run.Result.GeneratedSources.Length.ShouldBe(2);
    }

    [Theory(DisplayName = displayPrefix + "Should report only the refused mark when another model refers to it")]
    [InlineData("namespace Consumer { [OrmEntity] public class PostEntity { } }", "COHORM0001")]
    [InlineData("[assembly: OrmEntity(typeof(Post))]", "COHORM0008")]
    public void Generate_WithRefusedMark_ShouldAvoidConsequences(string other, string id)
    {
        string source = import + """
            [assembly: OrmEntity(typeof(Blog))]
            [assembly: OrmEntity(typeof(Shop.Post))]
            public record Blog(Shop.Post Article);
            public class Post { }
            namespace Shop { public record Post(Blog Owner); }
            """;

        var run = Run(import + other, secondPart: source);

        run.Diagnostics.Single().Id.ShouldBe(id);
    }

    [Fact(DisplayName = displayPrefix + "Should report a shared model error once and skip further errors in derived classes")]
    public void Generate_WithInvalidInheritedRelationship_ShouldNameTheDeclaringClassOnce()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(News))]
            [assembly: OrmEntity(typeof(Blog))]
            [assembly: OrmEntity(typeof(Archive))]
            public class User { }
            public class Page { public User[] Authors { get; } = []; }
            public class News : Page { }
            public class Blog : Page { }
            public class Archive : Blog { private Archive() { } }
            public class Reader { public void Clear(Consumer.ArchiveEntity page) => page.Authors = []; }
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0008");
        diagnostic.GetMessage().ShouldBe("'Blog' gives no entity, because 'Page.Authors' leads to 'UserEntity' and cannot be set; give it set or init, or write the cast to the model in a partial class");
        Emit(run.Output);
    }

    /// <summary>
    /// Both marks can lead to the same declaration that needs a partial modifier.
    /// </summary>
    /// <param name="mark">The optional mark on the entity itself.</param>
    [Theory(DisplayName = displayPrefix + "Should report a missing partial modifier once")]
    [InlineData("")]
    [InlineData("[OrmEntity(typeof(Note))]")]
    public void Generate_WithNonPartialEntity_ShouldReportItsDeclaration(string mark)
    {
        var run = Run(import + $$"""
            [assembly: OrmEntity(typeof(Note))]
            public class Note { }
            namespace Consumer { {{mark}} public class NoteEntity { } }
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0001");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("NoteEntity");
        run.Result.GeneratedSources.ShouldBeEmpty();
    }

    [Fact(DisplayName = displayPrefix + "Should keep the properties and both operator signatures after a model error")]
    public void Generate_WithMissingConstructor_ShouldStillSupplyTheEntity()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(Note))]
            [assembly: OrmEntity(typeof(Blog))]
            public class Note
            {
                private Note(int number) => Number = number;
                public int Number { get; }
                public int Id { get; init; }
                public Blog? Owner { get; set; }
            }
            public class Blog { public Note[]? Notes { get; set; } }
            public class Client
            {
                public Note Read(int id) => new Consumer.NoteEntity { Id = id, Number = id };
                public Consumer.NoteEntity Write(Note model) => model;
            }
            """);

        run.Diagnostics.Single().Id.ShouldBe("COHORM0008");
        var text = run.Result.GeneratedSources.Single(file => file.HintName == "Consumer.NoteEntity.g.cs").SourceText.ToString();
        text.Split("=> throw null!;").Length.ShouldBe(3);
    }

    [Theory(DisplayName = displayPrefix + "Should warn at the mark about a value the model cannot take back")]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_WithGetterOnly_ShouldWarnForEitherProject(bool external)
    {
        const string type = "public class Note { public int Id { get; } public int Computed => 5; }";
        const string source = import + "[assembly: OrmEntity(typeof(Note))]";
        var run = external ? Run(source, reference: MetadataReference.CreateFromImage(Emit(Compile(type, "Domain"))))
            : Run(source + type);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0009");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().ShouldBe("'Note.Id' is not kept, because the cast to 'Note' cannot set it; give it a setter or init, or give 'Note' a constructor parameter named after it");
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length).ShouldBe("OrmEntity(typeof(Note))");
    }

    [Theory(DisplayName = displayPrefix + "Should require a separate listing for the base of a listed model")]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_WithUnlistedBaseAsValue_ShouldSuggestListingTheBase(bool external)
    {
        const string models = """
            public class Party { public int Id { get; set; } }
            public class Person : Party { }
            public class User : Person { public int Rank { get; set; } }
            public record Order(Party Buyer);
            """;
        const string source = import + """
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Order))]
            """;

        var run = external ? Run(source, reference: MetadataReference.CreateFromImage(Emit(Compile(models, "Domain"))))
            : Run(source + models);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        diagnostic.GetMessage().ShouldBe("'OrderEntity.Buyer' cannot be stored as a value, because 'Party' is a base class of 'User', which is stored as an entity; list 'Party' too with [assembly: OrmEntity(typeof(Party))]");
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length).ShouldBe("OrmEntity(typeof(Order))");
        Emit(run.Output);
    }

    [Fact(DisplayName = displayPrefix + "Should distinguish different constructions of a listed model's base")]
    public void Generate_WithDifferentBaseTypeArguments_ShouldKeepTheUnrelatedValue()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Order))]
            public class Party<T> { public T Code { get; set; } = default!; }
            public class User : Party<int> { }
            public record Order(Party<string> Buyer);
            """, "Consumer.OrderEntity");

        run.Read().Properties.ShouldBe(["Buyer: String"]);
    }

    [Theory(DisplayName = displayPrefix + "Should warn when a computed relationship cannot be restored")]
    [InlineData("Post? Latest => null;", "Latest")]
    [InlineData("System.Collections.Generic.IReadOnlyList<Post> Lines => [];", "Lines")]
    [InlineData("System.Collections.Generic.IReadOnlyDictionary<string, Post> Index => throw null!;", "Index")]
    [InlineData("RepeatedField<Post> Results => new();", "Results")]
    [InlineData("RepeatedField<Post[]> Parts => new();", "Parts")]
    public void Generate_WithComputedRelationship_ShouldWarnAndOmitTheProperty(string declaration, string name)
    {
        var run = Run(import + $$"""
            [assembly: OrmEntity(typeof(Post))]
            [assembly: OrmEntity(typeof(Blog))]
            public record Post(int Id);
            public class RepeatedField<T> { }
            public class Blog { public {{declaration}} }
            """, "Consumer.BlogEntity");

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0009");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().ShouldBe($"'Blog.{name}' is not kept, because the cast to 'Blog' cannot set it; unless it is computed from others, give it a setter or init, or give 'Blog' a constructor parameter named after it");
        Probe(run.Output).Navigations.ShouldBeEmpty();
    }

    [Theory(DisplayName = displayPrefix + "Should warn only where an inherited property is first lost")]
    [InlineData("public int Number { get; }", "Number")]
    [InlineData("public Post? Latest => null;", "Latest")]
    public void Generate_WithLostInheritedProperty_ShouldWarnOnceAtTheBase(string declaration, string name)
    {
        const string mark = "OrmEntity(typeof(User))";
        string source = import + $$"""
            [assembly: OrmEntity(typeof(Admin))]
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Post))]
            public record Post(int Id);
            public class User { {{declaration}} }
            public class Admin : User { }
            """;

        var run = Run(source);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0009");
        string prefix = name == "Latest" ? "unless it is computed from others, " : "";
        diagnostic.GetMessage().ShouldBe($"'User.{name}' is not kept, because the cast to 'User' cannot set it; {prefix}give it a setter or init, or give 'User' a constructor parameter named after it");
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length).ShouldBe(mark);
        Emit(run.Output);
    }

    [Fact(DisplayName = displayPrefix + "Should warn at a derived model that cannot take back a value its base restores")]
    public void Generate_WithPropertyLostInDerivedConstructor_ShouldWarnAtDerivedModel()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Admin))]
            public class User
            {
                public User(int id) => Id = id;
                public int Id { get; }
            }
            public class Admin : User { public Admin() : base(1) { } }
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0009");
        diagnostic.GetMessage().ShouldBe("'User.Id' is not kept, because the cast to 'Admin' cannot set it; give it a setter or init, or give 'Admin' a constructor parameter named after it");
    }

    /// <summary>
    /// The base constructor can restore a relationship that the derived constructor loses.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should refuse a derived model that cannot take back an inherited relationship")]
    public void Generate_WithInheritedRelationship_ShouldReportAnErrorAtTheDerivedModel()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(Admin))]
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Post))]
            public record Post(int Id);
            public class User
            {
                public User(Post latest) => Latest = latest;
                public Post Latest { get; }
            }
            public class Admin : User { public Admin() : base(new Post(1)) { } }
            """, "Consumer.AdminEntity");

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0008");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldBe("'Admin' gives no entity, because 'User.Latest' leads to 'PostEntity' and cannot be set; give it set or init, or write the cast to the model in a partial class");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("OrmEntity(typeof(Admin))");
        Probe(run.Output).Navigations.ShouldBe(["Latest"]);
    }

    /// <summary>
    /// The first concrete model must restore the relationship declared by the abstract base.
    /// </summary>
    /// <param name="own">Whether the application supplies the property on the base entity.</param>
    [Theory(DisplayName = displayPrefix + "Should report a lost relationship only at the first concrete model")]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_WithRelationshipOnAbstractBase_ShouldWarnOnlyForAnApplicationProperty(bool own)
    {
        const string part = "namespace Consumer { public partial class PartyEntity { public List<AddressEntity>? Addresses { get; set; } } }";
        var run = Run(import + """
            using System.Collections.Generic;
            [assembly: OrmEntity(typeof(Party))]
            [assembly: OrmEntity(typeof(Company))]
            [assembly: OrmEntity(typeof(Person))]
            [assembly: OrmEntity(typeof(Employee))]
            [assembly: OrmEntity(typeof(Address))]
            public abstract class Party { public List<Address> Addresses { get; } = []; }
            public class Company : Party { }
            public class Person : Party { }
            public class Employee : Person { }
            public class Address { }
            """ + (own ? part : ""), "Consumer.EmployeeEntity");

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe(own ? "COHORM0009" : "COHORM0008");
        diagnostic.Severity.ShouldBe(own ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldBe(own
            ? "'Party.Addresses' is not kept, because the cast to 'Company' cannot set it; give it a setter or init, or give 'Company' a constructor parameter named after it"
            : "'Company' gives no entity, because 'Party.Addresses' leads to 'AddressEntity' and cannot be set; give it set or init, or write the cast to the model in a partial class");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("OrmEntity(typeof(Company))");
        Probe(run.Output).Navigations.ShouldBe(["Addresses"]);
    }

    [Fact(DisplayName = displayPrefix + "Should declare a value that only the derived model can take back")]
    public void Generate_WithPropertyKeptByDerivedConstructor_ShouldDeclareItThere()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Admin))]
            public class User { public int Id { get; protected set; } }
            public class Admin : User { public Admin(int id) => Id = id; }
            """, "Consumer.AdminEntity");

        run.Diagnostics.Single().GetMessage().ShouldBe("'User.Id' is not kept, because the cast to 'User' cannot set it; give it a setter or init, or give 'User' a constructor parameter named after it");
        Probe(run.Output).Properties.ShouldBe(["Id: Int32"]);
    }

    [Fact(DisplayName = displayPrefix + "Should report an invalid inherited value once at the mark of the generated base")]
    public void Generate_WithInvalidPropertyFromGeneratedBase_ShouldLocateTheListing()
    {
        byte[] domain = Emit(Compile("public class Empty { } public class Note { public Empty? Nothing { get; set; } }", "Domain"));
        var run = Run(import + """
            [assembly: OrmEntity(typeof(Note))]
            [OrmEntity] public partial class ArchivedEntity : Consumer.NoteEntity { }
            """, reference: MetadataReference.CreateFromImage(domain));

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0004");
        diagnostic.GetMessage().ShouldStartWith("'NoteEntity.Nothing' cannot be stored, because 'Empty' has no property");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("OrmEntity(typeof(Note))");
    }

    [Theory(DisplayName = displayPrefix + "Should distinguish a generated entity from the model of a marked descendant")]
    [InlineData("Consumer.NoteEntity[][]")]
    [InlineData("System.Collections.Generic.Dictionary<string, Consumer.NoteEntity>")]
    public void Generate_WithGeneratedEntityAsValue_ShouldSuggestThatEntity(string type)
    {
        var run = Run(import + $$"""
            [assembly: OrmEntity(typeof(Note))]
            public record Note(int Id);
            namespace Consumer { public partial class NoteEntity { } }
            [OrmEntity] public partial class ArchivedEntity : Consumer.NoteEntity { }
            [OrmEntity] public partial class Page { public {{type}}? Notes { get; set; } }
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        diagnostic.GetMessage().ShouldBe("'Page.Notes' cannot be stored as a value, because 'NoteEntity' is an entity; declare it as NoteEntity? or List<NoteEntity>?");
    }

    [Fact(DisplayName = displayPrefix + "Should visit each class once even when many paths lead to it")]
    public void Generate_WithManyWaysToOneClass_ShouldFinish()
    {
        string levels = string.Concat(Enumerable.Range(0, 40).Select(i =>
            $"public class L{i} {{ public L{i + 1}? A {{ get; set; }} public L{i + 1}? B {{ get; set; }} }} "));

        var run = Run(import + "[assembly: OrmEntity(typeof(User))] public record User(System.Collections.Generic.List<L0> Items); public class L40 { } " + levels,
            "Consumer.UserEntity");

        run.Read().Properties.ShouldBe(["Items: List`1"]);
    }

    [Fact(DisplayName = displayPrefix + "Should name each unlisted class in a network of mutual references")]
    public void Generate_WithMutuallyReferencingClasses_ShouldReportEachPropertyOnce()
    {
        string links = string.Concat(Enumerable.Range(1, 25).Select(i => $"public L{i}? To{i} {{ get; set; }} "));
        string classes = string.Concat(Enumerable.Range(1, 25).Select(i => $"public class L{i} {{ {links} }} "));

        var run = Run(import + "[assembly: OrmEntity(typeof(L25))] " + classes);

        run.Diagnostics.Select(d => d.Id).ShouldBe(Enumerable.Repeat("COHORM0003", 24));
        run.Diagnostics.Select(d => d.GetMessage()).ShouldBe(Enumerable.Range(1, 24).Select(i =>
            $"'L25Entity.To{i}' cannot be stored as a value, because 'L{i}' leads to 'L25', which is stored as an entity; list 'L{i}' too with [assembly: OrmEntity(typeof(L{i}))], or take 'L25' out of it"));
    }

    [Theory(DisplayName = displayPrefix + "Should name the unlisted class that leads back to the model")]
    [InlineData("OrderLine[]", "public record OrderLine(Order Owner);", "OrderLine")]
    [InlineData("System.Collections.Generic.List<Maybe<Line>>", "public record Line(Maybe<Order>? Owner);", "Line")]
    [InlineData("LineRef", "public record struct LineRef(Line Item); public record Line(Line? Next, Order Owner);", "Line")]
    public void Generate_WithUnlistedRelationship_ShouldSuggestTheClassInsideTheWrapper(string type, string declaration, string name)
    {
        var run = Run(import + $$"""
            [assembly: OrmEntity(typeof(Order))]
            public record Maybe<T>(T Value);
            public record Order({{type}} Lines);
            {{declaration}}
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        diagnostic.GetMessage().ShouldBe($"'OrderEntity.Lines' cannot be stored as a value, because '{name}' leads to 'Order', which is stored as an entity; list '{name}' too with [assembly: OrmEntity(typeof({name}))], or take 'Order' out of it");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("OrmEntity(typeof(Order))");
    }

    /// <summary>
    /// Listing the first class in the cycle breaks the recursive path through stored values.
    /// </summary>
    /// <param name="model">The listed model.</param>
    /// <param name="property">The property leading to the cycle.</param>
    /// <param name="declarations">The classes and any intervening wrappers.</param>
    /// <param name="name">The class the diagnostic should suggest listing.</param>
    [Theory(DisplayName = displayPrefix + "Should name the first unlisted class that contains itself")]
    [InlineData("User", "Others", "public class User { public System.Collections.Generic.List<Team>? Others { get; set; } } public class Team : User { }", "Team")]
    [InlineData("Note", "Product", "public record Note(Product? Product); public record Product(Person? Owner); public record Person(Person? Boss, Product? Favourite);", "Product")]
    [InlineData("Note", "Product", "public record Note(Product? Product); public record Product(Person? Owner); public class Person { public Person? Boss { get; set; } }", "Person")]
    [InlineData("User", "Home", "public record User(Maybe<Folder>? Home); public record Maybe<T>(T? Value); public record Folder(Maybe<Folder>? Parent);", "Folder")]
    [InlineData("User", "Home", "public record User(Link Home); public record struct Link(Folder Value); public record Folder(Link Parent);", "Folder")]
    public void Generate_WithRecursiveModel_ShouldSuggestTheFirstClassInTheCycle(string model, string property, string declarations, string name)
    {
        var run = Run(import + $"[assembly: OrmEntity(typeof({model}))] " + declarations);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        diagnostic.GetMessage().ShouldBe($"'{model}Entity.{property}' cannot be stored as a value, because '{name}' contains itself; "
            + $"list '{name}' too with [assembly: OrmEntity(typeof({name}))], or take '{name}' out of it");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe($"OrmEntity(typeof({model}))");
    }

    [Fact(DisplayName = displayPrefix + "Should identify an unlisted class that leads to the base of a listed model")]
    public void Generate_WithNestedBase_ShouldSuggestListingTheOuterClass()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Order))]
            public class Party { }
            public class User : Party { }
            public record Deal(Party Buyer);
            public record Order(Deal Contract);
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        diagnostic.GetMessage().ShouldBe("'OrderEntity.Contract' cannot be stored as a value, because 'Deal' leads to 'Party', a base class of 'User', which is stored as an entity; list 'Deal' too with [assembly: OrmEntity(typeof(Deal))], or take 'Party' out of it");
    }

    [Fact(DisplayName = displayPrefix + "Should store a list of values that only compute a model")]
    public void Generate_WithComputedModelInList_ShouldKeepTheValue()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(Note))]
            [assembly: OrmEntity(typeof(User))]
            public record Note(int Id);
            public record Details(int Number) { public Note? Latest => null; }
            public record User(System.Collections.Generic.List<Details> Items);
            """, "Consumer.UserEntity");

        run.Read().Properties.ShouldBe(["Items: Nullable`1[]"]);
    }

    /// <summary>
    /// A stack of values can be stored whole without reversing its elements.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should store an immutable stack of values as one value")]
    public void Generate_WithImmutableStackOfValues_ShouldKeepTheStack()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(User))]
            public record User(System.Collections.Immutable.ImmutableStack<int> Scores);
            """, "Consumer.UserEntity");

        var (navigations, properties) = run.Read();
        navigations.ShouldBeEmpty();
        properties.ShouldBe(["Scores: ImmutableStack`1"]);
    }

    [Theory(DisplayName = displayPrefix + "Should refuse listed models inside stored values at the property of the entity")]
    [InlineData("System.Collections.Generic.Dictionary<string, Note>")]
    [InlineData("Note[][]")]
    [InlineData("Note[,]")]
    [InlineData("Notes")]
    [InlineData("System.Collections.Generic.ISet<Note>")]
    [InlineData("System.Collections.Generic.IReadOnlySet<Note>")]
    [InlineData("System.Collections.Immutable.ImmutableStack<Note>")]
    [InlineData("System.Collections.Immutable.IImmutableStack<Note>")]
    [InlineData("Box<Box<Note>>[]")]
    [InlineData("Pair[]", "Pair")]
    [InlineData("System.Collections.Generic.List<Details>", "Details")]
    [InlineData("Details", "Details")]
    public void Generate_WithModelAsValue_ShouldIdentifyTheModel(string type, string? owner = null)
    {
        var run = Run(import + $$"""
            [assembly: OrmEntity(typeof(Note))]
            [assembly: OrmEntity(typeof(User))]
            public record Note(int Id);
            public record Details(Note Owner);
            public record Box<T>(T Content);
            public record Pair(Box<string> First, Box<Note> Second);
            public class Notes : System.Collections.Generic.List<Note> { }
            public record User({{type}} Items);
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        string reason = owner is null
            ? "'Note' is the model of the entity 'NoteEntity'; declare it as Note? or List<Note>? in 'User'"
            : $"'{owner}' leads to 'Note', which is stored as an entity; list '{owner}' too with [assembly: OrmEntity(typeof({owner}))], or take 'Note' out of it";
        diagnostic.GetMessage().ShouldBe($"'UserEntity.Items' cannot be stored as a value, because {reason}");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("OrmEntity(typeof(User))");
    }

    [Fact(DisplayName = displayPrefix + "Should suggest the entity type for a relationship in the application part")]
    public void Generate_WithModelInApplicationProperty_ShouldSuggestTheEntity()
    {
        var run = Run(import + """
            [assembly: OrmEntity(typeof(Note))]
            [assembly: OrmEntity(typeof(User))]
            public record Note(int Id);
            public record User(int Id);
            namespace Consumer { partial class UserEntity { public Note? Latest { get; set; } } }
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        diagnostic.GetMessage().ShouldBe("'UserEntity.Latest' cannot be stored as a value, because 'Note' is the model of the entity 'NoteEntity'; declare it as NoteEntity? or List<NoteEntity>?");
    }

    /// <summary>
    /// The fix belongs at the handwritten property where the list still contains models.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should suggest a list of entities where the application repeated the model property")]
    public void Generate_WithModelListInBothParts_ShouldIdentifyTheEntityProperty()
    {
        var run = Run(import + """
            using System.Collections.Generic;
            [assembly: OrmEntity(typeof(Order))]
            [assembly: OrmEntity(typeof(User))]
            public class Order { }
            public record User(List<Order>? Orders);
            namespace Consumer { partial class UserEntity { public List<Order>? Orders { get; set; } } }
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        diagnostic.GetMessage().ShouldBe("'UserEntity.Orders' cannot be stored as a value, because 'Order' is the model of the entity 'OrderEntity'; "
            + "declare it as OrderEntity? or List<OrderEntity>?");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("Orders");
        Emit(run.Output);
    }

    [Theory(DisplayName = displayPrefix + "Should recognize an unlisted model through the base of a handwritten entity")]
    [InlineData("", "COHORM0003", "'UserEntity.Notes' cannot be stored as a value, because 'Note' is the model of the entity 'NoteEntity'; remove it from 'User', or generate the entity from it with [OrmEntity(typeof(User))]")]
    [InlineData("public new System.Collections.Generic.List<NoteEntity>? Notes { get; set; }", "COHORM0010", "'UserEntity.Notes' hides 'User.Notes', so one object would have two values under one name; remove one of them, or override it, or generate the entity from 'User' with [OrmEntity(typeof(User))]")]
    public void Generate_WithInheritedModel_ShouldGiveAdviceForTheDeclaration(string own, string id, string message)
    {
        var run = Run(import + $$"""
            public class Note { public int Id { get; set; } }
            public class Child : Note { }
            [OrmEntity] public partial class NoteEntity : Child { }
            public class User { public Note[]? Notes { get; set; } }
            [OrmEntity] public partial class UserEntity : User { {{own}} }
            """);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe(id);
        diagnostic.GetMessage().ShouldBe(message);
    }

    [Fact(DisplayName = displayPrefix + "Should allow overrides, hiding a computed property and hiding inside a value object")]
    public void Generate_WithOneRestorableValue_ShouldKeepTheDerivedProperty()
    {
        var run = Run(import + """
            public class Values { public int Number { get; set; } }
            public class Details : Values { public new long Number { get; set; } }
            public class Base { public virtual int Id { get; set; } public int Count => 1; }
            [OrmEntity] public partial class Item : Base
            {
                public override int Id { get; set; }
                public new int Count { get; set; }
                public Details? Info { get; set; }
            }
            """, "Item");

        run.Read().Properties.ShouldBe(["Id: Int32", "Count: Int32", "Info: Int64?"]);
    }
}
