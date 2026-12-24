using System.Linq;

using Microsoft.CodeAnalysis;
using Shouldly;
using Xunit;

using static Assimalign.Cohesion.SourceGeneration.Orm.Tests.EntityGeneratorHarness;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Tests;

/// <summary>
/// Runs the generated conversions in an assembly compiled from application code.
/// </summary>
public sealed class ModelConversionTests
{
    private const string displayPrefix = "Cohesion Test [SourceGeneration.Orm] - Convert: ";

    [Fact(DisplayName = displayPrefix + "Should restore the most properties with the shortest applicable constructor")]
    public void Convert_WithConstructorChoices_ShouldRestoreReadOnlyProperties()
    {
        Check("""
            [assembly: OrmEntity(typeof(Note))]
            public class Note
            {
                public Note() { }
                public Note(int id, int other = 0, int last = 0) => Id = -1;
                internal Note(string title = "Untitled", int id = 0) { Title = title; Id = id; }
                public Note(string unrelated) => Id = -2;
                public int Id { get; }
                public string? Title { get; init; }
                public string? Body { get; internal set; }
                public string? Preview => Body;
            }
            """, """
            Note original = new(title: "Untitled", id: 5) { Body = "Hello" };
            NoteEntity entity = original;
            Note restored = entity;
            return entity.Id == 5 && restored.Id == 5 && restored.Title == "Untitled" && restored.Body == "Hello";
            """);
    }

    /// <summary>
    /// An untyped collection expression can select the array overload even when the model exposes a collection.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should pass a null list to the constructor that matches its property")]
    public void Convert_WithParamsOverload_ShouldUseTheCollectionParameter()
    {
        Check("""
            [assembly: OrmEntity(typeof(Order))]
            [assembly: OrmEntity(typeof(Line))]
            public record Line(int Id);
            public class Order
            {
                public Order(System.Collections.Generic.IReadOnlyCollection<Line>? lines) => Lines = lines;
                public Order(params Line[] lines) => throw new System.InvalidOperationException();
                public System.Collections.Generic.IReadOnlyCollection<Line>? Lines { get; }
            }
            """, """
            Order empty = new OrderEntity();
            Order full = new OrderEntity { Lines = [new LineEntity { Id = 1 }] };
            return empty.Lines is null && full.Lines?.Count == 1;
            """);
    }

    /// <summary>
    /// A parent supplied after construction needs a typed placeholder to bind the right overload.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should disambiguate a null constructor argument that closes a circle")]
    public void Convert_WithOverloadedParent_ShouldUseTheRelationshipParameter()
    {
        Check("""
            [assembly: OrmEntity(typeof(Category))]
            public class Category
            {
                public Category(Category? parent) => Parent = parent;
                public Category(string? parent) => throw new System.InvalidOperationException();
                public Category? Parent { get; set; }
            }
            """, """
            var row = new CategoryEntity();
            row.Parent = row;
            Category category = row;
            return ReferenceEquals(category, category.Parent);
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should skip optional parameters that have no property")]
    public void Convert_WithOptionalParameter_ShouldUseItsDefault()
    {
        Check("""
            [assembly: OrmEntity(typeof(Point))]
            public class Point
            {
                public Point(int x, int scale = 2) => X = x * scale;
                public int X { get; }
            }
            """, """
            Point point = new PointEntity { X = 3 };
            return point.X == 6;
            """);
    }

    [Theory(DisplayName = displayPrefix + "Should initialize required properties unless the constructor supplies them")]
    [InlineData("", 2)]
    [InlineData("[System.Diagnostics.CodeAnalysis.SetsRequiredMembers]", 1)]
    public void Convert_WithRequiredProperty_ShouldRespectConstructorContract(string attribute, int count)
    {
        Check($$"""
            [assembly: OrmEntity(typeof(Product))]
            public class Product
            {
                {{attribute}}
                public Product(int id) => Id = id;
                public int Calls;
                public required int Id { get; init { field = value; Calls++; } }
            }
            """, $$"""
            Product restored = new ProductEntity { Id = 4 };
            ProductEntity entity = restored;
            return restored.Calls == {{count}} && entity.Id == 4;
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should share values and leave entity-only properties at their defaults")]
    public void Convert_WithInheritedAndPrivateProperties_ShouldUseTheApplicationPart()
    {
        Check("""
            public record Name(string First, string Last);
            public record User(int Id, Name Name, string? Note, int Age);
            public class Row
            {
                public int Id { get; set; }
                public int Age { get; private set; }
                private string? Note { get; set; }
            }
            [OrmEntity(typeof(User))]
            public partial class UserRow : Row
            {
                private UserRow() { }
                public Name Name { get; private set; } = null!;
                public int Version { get; set; } = 1;
            }
            """, """
            User model = new(9, new Name("Grace", "Hopper"), "Admiral", 85);
            UserRow entity = model;
            User restored = entity;
            return entity.Version == 1 && restored is { Id: 9, Note: "Admiral", Age: 0 } && ReferenceEquals(model.Name, restored.Name);
            """, imports: "", warning: "'Row.Age' is not kept, because the cast to 'UserRow' cannot set it; give it a setter that 'UserRow' can call");
    }

    /// <summary>
    /// Listing the element type makes the list a relationship whose elements need conversion.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should share a list of values and copy a list of entities")]
    public void Convert_WithListsOfValuesAndEntities_ShouldCopyOnlyTheRelationship()
    {
        Check("""
            using System.Collections.Generic;
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Post))]
            public record Tag(string Name);
            public record Post(int Id);
            public record User(List<Tag> Tags, List<Post> Posts);
            """, """
            User model = new([new Tag("news")], [new Post(1)]);
            UserEntity entity = model;
            User restored = entity;
            return ReferenceEquals(model.Tags, entity.Tags) && ReferenceEquals(model.Tags, restored.Tags)
                && entity.Posts is [{ Id: 1 }] && restored.Posts is [{ Id: 1 }] && !ReferenceEquals(model.Posts, restored.Posts);
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should use implicit conversions on an application property")]
    public void Convert_WithEmailValue_ShouldConvertBothWays()
    {
        Check("""
            public record User(string Email);
            public readonly record struct Address(string Value)
            {
                public static implicit operator Address(string s) => new(s);
                public static implicit operator string(Address a) => a.Value;
            }
            [OrmEntity(typeof(User))]
            public partial class Row { public required Address Email { get; init; } }
            """, """
            Row entity = new User("me@example.org");
            User model = entity;
            return entity.Email.Value == model.Email && model.Email == "me@example.org";
            """, imports: "");
    }

    /// <summary>
    /// A partial class can implement the non-null contract or accept null like a generated conversion.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should accept application conversions with either nullability contract")]
    public void Convert_WithNonNullableAndNullableOperators_ShouldCompileWithoutWarnings()
    {
        Check("""
            public class User { public int Id { get; set; } }
            [OrmEntity(typeof(User))]
            public partial class UserEntity
            {
                public static implicit operator User(UserEntity entity) => new() { Id = entity.Id };
                public static implicit operator UserEntity(User model) => new() { Id = model.Id };
            }
            public record Note(int Id);
            [OrmEntity(typeof(Note))]
            public partial class NoteEntity
            {
                [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(entity))]
                public static implicit operator Note?(NoteEntity? entity) => entity is null ? null : new(entity.Id);
            }
            """, """
            UserEntity user = new User { Id = 1 };
            NoteEntity note = new Note(2);
            User restoredUser = user;
            Note restoredNote = note;
            return restoredUser.Id == 1 && restoredNote.Id == 2;
            """, imports: "");
    }

    [Theory(DisplayName = displayPrefix + "Should supply only the conversions the application left out")]
    [InlineData(true, false, 3)]
    [InlineData(false, true, 12)]
    [InlineData(true, true, 13)]
    public void Convert_WithApplicationOperators_ShouldRespectEachDirection(bool toModel, bool toEntity, int expected)
    {
        string read = toModel ? """
            [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(row))]
            public static implicit operator Note?(Row? row) => row is null ? null : Note.New((int)row.Id + 1);
            public long Id { get; set; }
            """ : "";
        string write = toEntity ? """
            [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(note))]
            public static implicit operator Row?(Note? note) => note is null ? null : new Row { Id = note.Id + 10 };
            """ : "";
        Check($$"""
            public class Note
            {
                {{(toModel ? "private" : "public")}} Note(int id) => Id = id;
                public int Id { get; }
                public static Note New(int id) => new(id);
            }
            [OrmEntity(typeof(Note))]
            public partial class Row
            {
                {{read}}
                {{write}}
            }
            """, $$"""
            Row row = Note.New(2);
            Note note = row;
            return note.Id == {{expected}};
            """, imports: "");
    }

    /// <summary>
    /// An unloaded author must survive a round trip even when both application operators dereference their input.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should keep null relationships out of application conversions in both directions")]
    public void Convert_WithApplicationCastsOnAuthor_ShouldPassOnlyLoadedAuthors()
    {
        Check("""
            [assembly: OrmEntity(typeof(Post))]
            [assembly: OrmEntity(typeof(User))]
            public class Post { public User? Author { get; set; } }
            public class User { public int Id { get; set; } }
            namespace Consumer
            {
                public partial class UserEntity
                {
                    public static implicit operator User(UserEntity? entity) => new() { Id = entity!.Id + 1 };
                    public static implicit operator UserEntity(User? model) => new() { Id = model!.Id + 2 };
                }
            }
            """, """
            PostEntity empty = new Post();
            Post unloaded = empty;
            PostEntity row = new Post { Author = new User { Id = 7 } };
            Post restored = row;
            return empty.Author is null && unloaded.Author is null && row.Author?.Id == 9 && restored.Author?.Id == 10;
            """);
    }

    /// <summary>
    /// Converting directly to an ancestor must preserve null before invoking the derived operator.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should keep a null entity out of its application conversion on the way to a base model")]
    public void Convert_WithApplicationCastOnDerivedEntity_ShouldPassOnlyPresentEntities()
    {
        Check("""
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Admin))]
            public class User { public int Id { get; set; } }
            public class Admin : User { }
            namespace Consumer
            {
                public partial class AdminEntity
                {
                    public static implicit operator Admin(AdminEntity? entity) => new() { Id = entity!.Id + 1 };
                }
            }
            """, """
            AdminEntity? empty = null;
            User? absent = empty;
            User present = new AdminEntity { Id = 4 };
            return absent is null && present is Admin { Id: 5 };
            """);
    }

    [Theory(DisplayName = displayPrefix + "Should keep null lists distinct from empty lists in both directions")]
    [InlineData("Item[]")]
    [InlineData("System.Collections.Generic.List<Item>")]
    [InlineData("System.Collections.Generic.IReadOnlyList<Item>")]
    [InlineData("System.Collections.Generic.IEnumerable<Item>")]
    [InlineData("System.Collections.Generic.HashSet<Item>")]
    [InlineData("System.Collections.Immutable.ImmutableArray<Item>")]
    [InlineData("System.Collections.Immutable.IImmutableList<Item>")]
    [InlineData("System.Collections.Immutable.IImmutableSet<Item>")]
    [InlineData("System.Collections.Immutable.ImmutableQueue<Item>")]
    public void Convert_WithLists_ShouldRespectModelNullability(string list)
    {
        string absent = list.EndsWith("Array<Item>") ? "default" : "null!";
        Check($$"""
            [assembly: OrmEntity(typeof(Cart))]
            [assembly: OrmEntity(typeof(Item))]
            public record Item(int Id);
            public record Cart({{list}} Always, {{list}}? Sometimes);
            """, $$"""
            CartEntity unloaded = new Cart({{absent}}, null);
            Cart empty = unloaded;
            CartEntity filled = new Cart([new Item(7)], []);
            Cart restored = filled;
            return unloaded.Always is null && unloaded.Sometimes is null
                && !System.Linq.Enumerable.Any(empty.Always) && empty.Sometimes is null
                && filled.Always![0].Id == 7 && filled.Sometimes!.Count == 0
                && System.Linq.Enumerable.Single(restored.Always).Id == 7 && restored.Sometimes is not null;
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should treat an unset nullable immutable array as an unloaded list")]
    public void Convert_WithDefaultImmutableArray_ShouldLeaveTheListNull()
    {
        Check("""
            [assembly: OrmEntity(typeof(Cart))]
            [assembly: OrmEntity(typeof(Item))]
            public record Item(int Id);
            public record Cart(System.Collections.Immutable.ImmutableArray<Item>? Items);
            """, """
            CartEntity entity = new Cart(default(System.Collections.Immutable.ImmutableArray<Item>));
            Cart model = entity;
            return entity.Items is null && model.Items is null;
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should keep values and lists optional for a model without nullable annotations")]
    public void Convert_WithObliviousModel_ShouldPreserveNulls()
    {
        byte[] domain = Emit(Compile("""
            #nullable disable
            public record Cart(string Name, Item[] Items);
            public record Item(int Id);
            """, "Shop"));
        var run = Run("""
            using Assimalign.Cohesion.Orm;
            [assembly: OrmEntity(typeof(Cart))]
            [assembly: OrmEntity(typeof(Item))]
            public static class Probe
            {
                public static bool Read()
                {
                    Cart cart = new Consumer.CartEntity();
                    return cart.Items is null && cart.Name is null;
                }
            }
            """, reference: MetadataReference.CreateFromImage(domain));

        run.Diagnostics.ShouldBeEmpty();
        Execute<bool>(run.Output, domain).ShouldBeTrue();
        var cart = run.Result.GeneratedSources.Single(file => file.HintName == "Consumer.CartEntity.g.cs");
        cart.SourceText.ToString().ShouldContain("new(\"Name\", typeof(string), typeof(string), false)", Case.Sensitive);
    }

    [Fact(DisplayName = displayPrefix + "Should use reference identity for a cycle and keep equal objects distinct")]
    public void Convert_WithSelfReference_ShouldPreserveIdentityAndNulls()
    {
        Check("""
            [assembly: OrmEntity(typeof(Category))]
            public class Category
            {
                public Category? Parent { get; set; }
                public Category[]? Children { get; set; }
                public override bool Equals(object? other) => other is Category;
                public override int GetHashCode() => 0;
            }
            """, """
            var root = new Category();
            var child = new Category { Parent = root };
            root.Children = [child, child];
            CategoryEntity entity = root;
            Category restored = entity;
            return entity.Parent is null && ReferenceEquals(entity.Children![0].Parent, entity)
                && ReferenceEquals(entity.Children[0], entity.Children[1])
                && restored.Parent is null && ReferenceEquals(restored.Children![0].Parent, restored)
                && ReferenceEquals(restored.Children[0], restored.Children[1]);
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should preserve a cycle through a derived model in both directions")]
    public void Convert_WithPolymorphicCycle_ShouldShareTheDictionary()
    {
        Check("""
            [assembly: OrmEntity(typeof(Node))]
            [assembly: OrmEntity(typeof(Folder))]
            [assembly: OrmEntity(typeof(Root))]
            public abstract class Node { }
            public class Folder : Node { public Root? Parent { get; set; } }
            public class Root { public required Node[] Nodes { get; set; } }
            """, """
            var root = new Root { Nodes = [] };
            root.Nodes = [new Folder { Parent = root }];
            RootEntity entity = root;
            Root restored = entity;
            return entity.Nodes![0] is FolderEntity folder && ReferenceEquals(folder.Parent, entity)
                && restored.Nodes[0] is Folder copy && ReferenceEquals(copy.Parent, restored);
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should preserve the buyer's actual type when the base is listed too")]
    public void Convert_WithListedBase_ShouldKeepValuesOfTheDerivedBuyer()
    {
        Check("""
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Order))]
            [assembly: OrmEntity(typeof(Party))]
            public class Party { public int Id { get; set; } }
            public class User : Party { public int Rank { get; set; } }
            public record Order(Party Buyer);
            """, """
            OrderEntity order = new Order(new User { Id = 1, Rank = 3 });
            Order restored = order;
            return order.Buyer is UserEntity { Id: 1, Rank: 3 } && restored.Buyer is User { Id: 1, Rank: 3 };
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should dispatch both casts and allow direct assignment to every listed base")]
    public void Convert_WithDerivedModels_ShouldKeepKindsAndInheritedValues()
    {
        Check("""
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Admin))]
            [assembly: OrmEntity(typeof(Owner))]
            [assembly: OrmEntity(typeof(Group))]
            public record User(int Id);
            public record Staff(int Id, string Team) : User(Id);
            public record Admin(int Id, string Team, int Level) : Staff(Id, Team);
            public record Owner(int Id, string Team, int Level, int Code) : Admin(Id, Team, Level);
            public record Group(User[] Users);
            namespace Consumer { public partial class UserEntity { public int Level { get; set; } } }
            """, """
            GroupEntity group = new Group([new User(1), new Admin(2, "A", 3), new Owner(4, "B", 5, 6)]);
            OwnerEntity owner = (OwnerEntity)group.Users![2];
            User first = owner;
            Admin second = owner;
            Group restored = group;
            return first is Owner { Id: 4 } && second is Owner { Level: 5 } && owner.Team == "B"
                && restored.Users is [User { Id: 1 }, Admin { Level: 3 }, Owner { Code: 6 }];
            """);
    }

    [Theory(DisplayName = displayPrefix + "Should identify an unlisted concrete type when there is no base to construct")]
    [InlineData("abstract", "")]
    [InlineData("", "abstract")]
    public void Convert_WithAbstractBase_ShouldIdentifyUnknownTypes(string model, string entity)
    {
        Check($$"""
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Admin))]
            public {{model}} class User { }
            public class Admin : User { }
            namespace Consumer { public {{entity}} partial class UserEntity { } }
            namespace Shop
            {
                public class Card : User { }
                public class CardEntity : UserEntity { }
            }
            """, """
            try { UserEntity row = (User)new Shop.Card(); return false; }
            catch (System.InvalidOperationException ex) when (ex.Message == "No entity is generated for 'Shop.Card'; list it with [assembly: OrmEntity(typeof(Card))].") { }
            try { User model = (UserEntity)new Shop.CardEntity(); return false; }
            catch (System.InvalidOperationException ex) when (ex.Message == "'Shop.CardEntity' has no model; name it with [OrmEntity(typeof(...))] on that class.") { }
            return typeof(UserEntity).IsAbstract;
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should let an application cast supply a property whose setter it cannot call directly")]
    public void Convert_WithOwnCastAndPrivateBaseSetter_ShouldAcceptTheApplicationAssignment()
    {
        Check("""
            public record User(int Id);
            public class Entry
            {
                protected Entry(int id) => Id = id;
                public int Id { get; private set; }
            }
            [OrmEntity(typeof(User))]
            public partial class Row : Entry
            {
                private Row(int id) : base(id) { }
                [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(user))]
                public static implicit operator Row?(User? user) => user is null ? null : new Row(user.Id);
            }
            """, """
            Row row = new User(7);
            User copy = row;
            return copy.Id == 7;
            """, imports: "");
    }

    [Fact(DisplayName = displayPrefix + "Should keep an application relationship to a handwritten entity when it provides both casts")]
    public void Convert_WithHandwrittenRelationship_ShouldAcceptCustomConversions()
    {
        Check("""
            public class Note { public int Number { get; set; } }
            [OrmEntity] public partial class NoteEntity : Note { }
            public record Book(Note? First);
            [OrmEntity(typeof(Book))]
            public partial class Row
            {
                public NoteEntity? First { get; set; }

                [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(row))]
                public static implicit operator Book?(Row? row) => row is null ? null : new Book(row.First);

                [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(book))]
                public static implicit operator Row?(Book? book) => book is null ? null : new Row { First = book.First as NoteEntity };
            }
            """, """
            Row row = new Book(new NoteEntity { Number = 42 });
            Book book = row;
            return book.First?.Number == 42;
            """, imports: "");
    }

    [Fact(DisplayName = displayPrefix + "Should leave out a reverse assignment to a read-only application property")]
    public void Convert_WithReadOnlyProperty_ShouldKeepTheEntityDefault()
    {
        Check("""
            public record User(int Id) { public object? Kind { get; init; } public int Twice => Id * 2; }
            [OrmEntity(typeof(User))]
            public partial class Row { public int Id => 42; public string Kind => "row"; public string Twice => "text"; }
            """, """
            Row row = new User(3);
            User user = row;
            return user.Id == 42 && user.Kind is "row";
            """, imports: "");
    }

    [Fact(DisplayName = displayPrefix + "Should accept null in either direction without entering a conversion")]
    public void Convert_WithNullSource_ShouldReturnNull()
    {
        Check("""
            [assembly: OrmEntity(typeof(User))]
            public record User(int Id);
            """, """
            User? model = (UserEntity?)null;
            UserEntity? entity = (User?)null;
            return model is null && entity is null;
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should leave a conversion to a listed base to the application")]
    public void Convert_WithOwnCastToBase_ShouldNotWriteASecond()
    {
        Check("""
            [assembly: OrmEntity(typeof(User))]
            [assembly: OrmEntity(typeof(Admin))]
            public record User(int Id);
            public record Admin(int Id) : User(Id);
            namespace Consumer
            {
                public partial class AdminEntity
                {
                    public static implicit operator User?(AdminEntity? entity) => new Admin(42);
                }
            }
            """, """
            User? user = new AdminEntity { Id = 1 };
            return user?.Id == 42;
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should accept a required entity property supplied by its constructor")]
    public void Convert_WithConstructorThatSetsRequired_ShouldUseIt()
    {
        Check("""
            public record User(int Id);
            [OrmEntity(typeof(User))]
            public partial class Row
            {
                [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
                public Row() => Kind = "user";
                public required string Kind { get; init; }
            }
            """, """
            Row row = new User(3);
            return row is { Id: 3, Kind: "user" };
            """, imports: "");
    }

    [Theory(DisplayName = displayPrefix + "Should preserve a cycle created only by the conversion to the entity")]
    [InlineData("public Order? Order { get; set; }", "new Line { Order = order }")]
    [InlineData("public Order? Order { get; init; }", "new Line { Order = order }")]
    [InlineData("public Line(int id, Order order) => (Id, Order) = (id, order); public Order Order { get; }", "new Line(2, order)")]
    public void Convert_WithComputedListOnModel_ShouldLinkRowsToOneOrder(string relationship, string create)
    {
        Check($$"""
            [assembly: OrmEntity(typeof(Order))]
            [assembly: OrmEntity(typeof(Line))]
            public class Order
            {
                private readonly System.Collections.Generic.List<Line> _lines = [];
                public System.Collections.Generic.IReadOnlyList<Line> Lines => _lines;
                public void Add(Line line) => _lines.Add(line);
            }
            public class Line { public int Id { get; set; } {{relationship}} }
            namespace Consumer { partial class OrderEntity { public System.Collections.Generic.List<LineEntity>? Lines { get; set; } } }
            """, $$"""
            var order = new Order();
            order.Add({{create}});
            OrderEntity entity = order;
            Line restored = entity.Lines![0];
            return ReferenceEquals(entity.Lines[0].Order, entity) && restored.Order?.Lines.Count == 0;
            """, warning: "'Order.Lines' is not kept, because the cast to 'Order' cannot set it; unless it is computed from others, give it a setter or init, or give 'Order' a constructor parameter named after it");
    }

    [Fact(DisplayName = displayPrefix + "Should end a cycle of init properties at an application conversion to the model")]
    public void Convert_WithOwnCastToModel_ShouldStopFollowingTheOrder()
    {
        Check("""
            [assembly: OrmEntity(typeof(Order))]
            [assembly: OrmEntity(typeof(Line))]
            public class Order { public Line[]? Lines { get; init; } }
            public class Line { public Order? Order { get; init; } }
            namespace Consumer
            {
                partial class LineEntity
                {
                    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(entity))]
                    public static implicit operator Line?(LineEntity? entity) => entity is null ? null : new Line();
                }
            }
            """, """
            var lines = new Line[1];
            var order = new Order { Lines = lines };
            lines[0] = new Line { Order = order };
            OrderEntity entity = order;
            Order restored = entity;
            return ReferenceEquals(entity.Lines![0].Order, entity) && restored.Lines![0].Order is null;
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should keep a cycle on the way to the model when the application supplies the other cast")]
    public void Convert_WithOwnCastToEntity_ShouldCloseTheModelCycle()
    {
        Check("""
            [assembly: OrmEntity(typeof(Order))]
            [assembly: OrmEntity(typeof(Line))]
            public class Order { public Line[]? Lines { get; set; } }
            public class Line { public Order? Order { get; set; } }
            namespace Consumer
            {
                partial class LineEntity
                {
                    public OrderEntity? Order { get; init; }
                    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(model))]
                    public static implicit operator LineEntity?(Line? model) => model is null ? null : new LineEntity();
                }
            }
            """, """
            var entity = new OrderEntity();
            entity.Lines = [new LineEntity { Order = entity }];
            Order order = entity;
            OrderEntity copy = order;
            return ReferenceEquals(order.Lines![0].Order, order) && copy.Lines![0].Order is null;
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should reuse employees across lists leading to a cycle and leave application member names free")]
    public void Convert_WithPathToCycle_ShouldShareTheEmployeesInBothDirections()
    {
        Check("""
            [assembly: OrmEntity(typeof(Company))]
            [assembly: OrmEntity(typeof(Team))]
            [assembly: OrmEntity(typeof(Employee))]
            public record Company(Team[] Teams);
            public record Team(Employee[] People);
            public class Employee
            {
                public Employee? Manager { get; set; }
                public Employee[]? Reports { get; set; }
            }
            namespace Consumer { partial class EmployeeEntity { public int ToModel => 1; public int ToEntity => 2; } }
            """, """
            var boss = new Employee();
            var worker = new Employee { Manager = boss };
            boss.Reports = [worker];
            CompanyEntity company = new Company([new Team([boss]), new Team([worker, boss])]);
            Company copy = company;
            var manager = company.Teams![0].People![0];
            var restored = copy.Teams[0].People[0];
            return manager.ToModel + manager.ToEntity == 3 && ReferenceEquals(manager, company.Teams[1].People![1])
                && ReferenceEquals(manager.Reports![0], company.Teams[1].People![0])
                && ReferenceEquals(restored, copy.Teams[1].People[1]) && ReferenceEquals(restored, copy.Teams[1].People[0].Manager);
            """);
    }

    [Theory(DisplayName = displayPrefix + "Should defer a cyclic constructor argument that accepts null or is optional")]
    [InlineData("Node? parent")]
    [InlineData("Node parent = null!")]
    public void Convert_WithDeferredConstructorReference_ShouldRestoreTheCycle(string parameter)
    {
        Check($$"""
            [assembly: OrmEntity(typeof(Node))]
            public class Node
            {
                public Node({{parameter}}) => Parent = parent;
                public Node? Parent { get; set; }
            }
            """, """
            var row = new NodeEntity();
            row.Parent = row;
            Node node = row;
            return ReferenceEquals(node, node.Parent);
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should supply empty lists to constructors and required setters before closing a cycle")]
    public void Convert_WithDeferredLists_ShouldAllowCopiesAndImmutableArrays()
    {
        Check("""
            [assembly: OrmEntity(typeof(Node))]
            public class Node
            {
                public Node(Node[] children) => Children = [.. children];
                public Node[] Children { get; set; }
                public required System.Collections.Immutable.ImmutableArray<Node> Peers { get; set; }
            }
            """, """
            var row = new NodeEntity();
            row.Children = [row];
            row.Peers = [row];
            Node node = row;
            return ReferenceEquals(node, node.Children[0]) && ReferenceEquals(node, node.Peers[0]);
            """);
    }

    [Theory(DisplayName = displayPrefix + "Should pass null through without invoking either value conversion")]
    [InlineData("record")]
    [InlineData("readonly record struct")]
    public void Convert_WithNullableApplicationProperty_ShouldBypassOperatorsForNull(string declaration)
    {
        Check($$"""
            public record Mail(string? Address);
            public {{declaration}} Email(string Value)
            {
                public static implicit operator string(Email email) => email.Value;
                public static implicit operator Email(string value) => new(value ?? throw new System.ArgumentNullException());
            }
            [OrmEntity(typeof(Mail))] public partial class Row { public Email? Address { get; set; } }
            """, """
            Row empty = new Mail((string?)null);
            Mail copy = empty;
            Row full = new Mail("text");
            Mail restored = full;
            return empty.Address is null && copy.Address is null && restored.Address == "text";
            """, imports: "");
    }

    [Fact(DisplayName = displayPrefix + "Should refuse an unlisted sibling without losing what it adds")]
    public void Convert_WithUnlistedSibling_ShouldIdentifyItsType()
    {
        Check("""
            [assembly: OrmEntity(typeof(Notification))]
            [assembly: OrmEntity(typeof(Email))]
            public class Notification { }
            public class Email : Notification { }
            public class Sms : Notification { public int Id { get; init; } }
            """, """
            NotificationEntity known = new Notification();
            try { NotificationEntity other = (Notification)new Sms(); return false; }
            catch (System.InvalidOperationException ex)
            {
                return known.GetType() == typeof(NotificationEntity)
                    && ex.Message == "No entity is generated for 'Sms'; list it with [assembly: OrmEntity(typeof(Sms))].";
            }
            """);
    }

    /// <summary>
    /// Dispatch through a list of the base type must preserve the data of every listed kind or refuse the conversion.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should identify an unlisted subclass of a listed derived model in a list")]
    public void Convert_WithUnlistedClassBelowDoctor_ShouldRefuseTheSurgeon()
    {
        Check("""
            [assembly: OrmEntity(typeof(Ward))]
            [assembly: OrmEntity(typeof(Staff))]
            [assembly: OrmEntity(typeof(Doctor))]
            public record Ward(System.Collections.Generic.List<Staff>? Staff);
            public class Staff { }
            public class Doctor : Staff { }
            public class Surgeon : Doctor { public string? Specialty { get; set; } }
            """, """
            try { WardEntity row = new Ward([new Surgeon()]); return false; }
            catch (System.InvalidOperationException ex)
            {
                return ex.Message == "No entity is generated for 'Surgeon'; list it with [assembly: OrmEntity(typeof(Surgeon))].";
            }
            """);
    }

    [Fact(DisplayName = displayPrefix + "Should convert a derived object as its base when no derived class is listed")]
    public void Convert_WithNoListedSubclasses_ShouldUseTheBase()
    {
        Check("""
            [assembly: OrmEntity(typeof(User))]
            public record User(int Id);
            public record Admin(int Id) : User(Id);
            """, """
            UserEntity user = new Admin(7);
            return user.Id == 7;
            """);
    }

    [Theory(DisplayName = displayPrefix + "Should use an inherited accessor when the application overrides only one")]
    [InlineData("get => base.Id;")]
    [InlineData("set => base.Id = value;")]
    public void Convert_WithOneOverriddenAccessor_ShouldUseBoth(string accessor)
    {
        Check($$"""
            public record Note(int Id);
            public class Base { public virtual int Id { get; set; } }
            [OrmEntity(typeof(Note))] public partial class Row : Base { public override int Id { {{accessor}} } }
            """, """
            Row row = new Note(42);
            Note restored = row;
            return restored.Id == 42;
            """, imports: "");
    }

    [Fact(DisplayName = displayPrefix + "Should pass a property to a constructor taking its interface and skip forbidden overloads")]
    public void Convert_WithInterfaceParameter_ShouldSelectTheCallableConstructor()
    {
        Check("""
            [assembly: OrmEntity(typeof(Book))]
            public class Book
            {
                [System.Obsolete("Use tags", true)]
                public Book(System.Collections.Generic.IReadOnlyList<string> tags) => throw null!;
                public Book(System.Collections.Generic.IEnumerable<string> tags, int count = 1) => Tags = [.. tags];
                public System.Collections.Generic.IReadOnlyList<string> Tags { get; }
            }
            """, """
            Book book = new BookEntity { Tags = ["red"] };
            BookEntity row = book;
            return row.Tags is ["red"];
            """);
    }

    private static void Check(string declarations, string body, string imports = "using Consumer;", string? warning = null)
    {
        var run = Run($$"""
            using Assimalign.Cohesion.Orm;
            {{imports}}
            {{declarations}}
            public static class Probe
            {
                public static bool Read()
                {
                    {{body}}
                }
            }
            """);

        if (warning is null)
        {
            run.Diagnostics.ShouldBeEmpty();
        }
        else
        {
            var diagnostic = run.Diagnostics.Single();
            diagnostic.Id.ShouldBe("COHORM0009");
            diagnostic.GetMessage().ShouldBe(warning);
        }
        Execute<bool>(run.Output).ShouldBeTrue();
    }
}
