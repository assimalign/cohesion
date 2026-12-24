using System.Collections.Generic;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.SourceGeneration.Orm.Tests.EntityGeneratorHarness;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Tests;

/// <summary>
/// Creates, reads and changes entities through the generated code, in an assembly compiled from application code.
/// </summary>
public sealed class EntityAccessTests
{
    private const string displayPrefix = "Cohesion Test [SourceGeneration.Orm] - Access: ";

    /// <summary>
    /// Creates an entity from the values that another one holds, and reads them once more.
    /// </summary>
    /// <param name="declarations">The entity <c>Item</c> and the types of its properties.</param>
    /// <param name="entity">The expression that creates the entity.</param>
    /// <param name="expected">The stored values.</param>
    [Theory(DisplayName = displayPrefix + "Should create an equal entity from the values it stores")]
    [MemberData(nameof(Entities))]
    public void Create_WithStoredValues_ShouldRestoreThem(string declarations, string entity, string expected)
        => Read(declarations, $"""
            Item original = {entity};
            var copy = Create<Item>(Values(original));
            return Text(Values(original)) + (Text(Values(original)) == Text(Values(copy)) ? "" : " became " + Text(Values(copy)));
            """).ShouldBe(expected);

    [Fact(DisplayName = displayPrefix + "Should leave an initial list of related entities out of a created entity")]
    public void Create_WithInitialList_ShouldLeaveTheRelationshipUnloaded()
        => Read("""
            [OrmEntity] public partial class Item { public int Id { get; set; } public System.Collections.Generic.List<Item> Parts { get; set; } = []; public Item? Owner { get; set; } }
            """, """
            var created = Create<Item>([1]);
            return $"{created.Id} {created.Parts is null} {created.Owner is null} {new Item().Parts.Count}";
            """).ShouldBe("1 True True 0");

    [Fact(DisplayName = displayPrefix + "Should refuse to create an abstract entity and still read one")]
    public void Create_WithAbstractEntity_ShouldThrow()
        => Read("""
            [OrmEntity] public abstract partial class Notice(int id) { public int Id { get; } = id; public string? Text { get; set; } }
            [OrmEntity] public partial class Mail(int id) : Notice(id) { public string? Address { get; set; } }
            """, """
            var mail = new Mail(3) { Text = "a", Address = "b" };
            return Text(Values<Notice>(mail)) + " " + Text(Values(mail)) + " " + Try(() => Create<Notice>([1, null]));
            """).ShouldBe("3|'a' 3|'a'|'b' NotSupportedException: 'Notice' is abstract, so no object of it can be created.");

    /// <summary>
    /// A foreign key follows its relationship, and that needs a way to set one value of an existing entity.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should replace a single value even when its setter is out of reach for others")]
    public void SetValue_WithSingleValues_ShouldReplaceThem()
        => Read("""
            public readonly record struct Id(int Value);
            public abstract class Base<T> { public T? Key { get; private set; } }
            [OrmEntity] public partial class Item : Base<string> { public Id Parent { get; init; } public Id? Other { get; private set; } public System.Collections.Generic.List<Id>? Ids { get; set; } }
            """, """
            var item = new Item { Parent = new(1) };
            string before = Text(Values(item));
            Set(item, 0, "k"); Set(item, 1, 2); Set(item, 2, 3); Set(item, 3, new int[] { 4 });
            string after = Text(Values(item));
            Set(item, 2, null);
            return $"{before} {after} {item.Other is null}";
            """).ShouldBe("null|1|null|null 'k'|2|3|[4] True");

    [Fact(DisplayName = displayPrefix + "Should refuse to replace a value without a setter or inside a value object")]
    public void SetValue_WithFixedValue_ShouldThrow()
        => Read("""
            public record Name(string First, string Last);
            [OrmEntity] public partial class Item(int id) { public int Id { get; } = id; public Name? Full { get; set; } }
            """, """
            var item = new Item(1);
            return Try(() => Set(item, 0, 2)) + " / " + Try(() => Set(item, 1, "a")) + " / " + item.Id;
            """).ShouldBe("NotSupportedException: This value of 'Item' cannot be replaced on its own, because it has no setter or is a part of a value object. / "
                + "NotSupportedException: This value of 'Item' cannot be replaced on its own, because it has no setter or is a part of a value object. / 1");

    [Fact(DisplayName = displayPrefix + "Should read and fill relationships by their place")]
    public void SetNavigation_WithEachKind_ShouldFillIt()
        => Read("""
            [OrmEntity] public partial class Item
            {
                public int Id { get; set; }
                public Item? Owner { get; private set; }
                public System.Collections.Generic.IReadOnlyList<Item>? Parts { get; init; }
            }
            """, """
            var item = new Item();
            Fill(item, 0, new Item { Id = 1 });
            Fill(item, 1, new System.Collections.Generic.List<Item> { new() { Id = 2 }, new() { Id = 3 } });
            string filled = $"{((Item)Get(item, 0)!).Id} {item.Parts!.Count} {ReferenceEquals(Get(item, 1), item.Parts)}";
            Fill(item, 0, null);
            return filled + $" {Get(item, 0) is null} " + Try(() => Get(item, 2)).Split(':')[0] + " " + Try(() => Fill(item, -1, null)).Split(':')[0];
            """).ShouldBe("1 2 True True ArgumentOutOfRangeException ArgumentOutOfRangeException");

    /// <summary>
    /// A model that lacks a value must not overwrite what the database has stored for it.
    /// </summary>
    [Fact(DisplayName = displayPrefix + "Should tell a value that the model lacks from one that was set afterwards")]
    public void HasValue_WithEntityOnlyValues_ShouldNoticeWhatWasSet()
        => Read("""
            [assembly: OrmEntity(typeof(User))]
            public class User { public int Id { get; set; } public string? Name { get; set; } }
            namespace Consumer
            {
                public record Place(string? City, int Zip);
                partial class UserEntity
                {
                    public System.DateTime CreatedAt { get; set; } = System.DateTime.UtcNow;
                    public System.Collections.Generic.List<int> Marks { get; set; } = [1];
                    public Place? Home { get; set; }
                }
            }
            """, """
            UserEntity user = new User { Id = 1 };
            string converted = Text(Known(user));
            user.Marks.Add(2);
            user.Home = new Place(null, 5);
            return $"{converted} {Text(Known(user))} {Text(Known(new UserEntity()))} {Text(Known(Create<UserEntity>(Values(user))))}";
            """, "using Consumer;").ShouldBe("False|False|False|False|True|True False|True|True|True|True|True True|True|True|True|True|True True|True|True|True|True|True");

    [Fact(DisplayName = displayPrefix + "Should leave the values of an entity alone that the application converts itself")]
    public void HasValue_WithApplicationCast_ShouldReportEveryValue()
        => Read("""
            [assembly: OrmEntity(typeof(User))]
            public class User { public int Id { get; set; } }
            namespace Consumer
            {
                partial class UserEntity
                {
                    public string? Extra { get; set; }
                    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(user))]
                    public static implicit operator UserEntity?(User? user) => user is null ? null : new() { Id = user.Id, Extra = "own" };
                }
            }
            """, """
            UserEntity user = new User { Id = 1 };
            return Text(Values(user)) + " " + Text(Known(user));
            """, "using Consumer;").ShouldBe("'own'|1 True|True");

    [Fact(DisplayName = displayPrefix + "Should convert a single value to its stored form and back")]
    public void Members_WithConversions_ShouldDescribeBothDirections()
        => Read("""
            public readonly record struct Id(int Value);
            public record Handle(Id Inner);
            public record Name(string? First, int Rank);
            public class Tag { public string Text = ""; public static implicit operator string(Tag tag) => tag.Text; public static implicit operator Tag(string text) => new() { Text = text }; }
            [OrmEntity] public partial record Item(Handle Key, Tag? Label, Name? Full, System.Collections.Generic.List<Id> Ids, int Plain);
            """, """
            var key = Member<Item>("Key"); var label = Member<Item>("Label"); var full = Member<Item>("Full"); var ids = Member<Item>("Ids"); var plain = Member<Item>("Plain");
            return string.Join(" ", key.StoredPath, key.ToStored!(new Handle(new(4))), key.FromStored!(5),
                label.StoredPath ?? "-", label.ToStored!((Tag)"x"), ((Tag)label.FromStored!("y")!).Text, label.FromStored!(null) is null,
                full.StoredPath ?? "-", full.ToStored is null, full.FromStored!(new object?[] { null, 2 }), full.FromStored!(new object?[] { null, null }) is null,
                ids.StoredPath ?? "-", Text((int[])ids.ToStored!(new System.Collections.Generic.List<Id> { new(1), new(2) })!), ((System.Collections.Generic.List<Id>)ids.FromStored!(new[] { 3 })!)[0],
                plain.StoredPath ?? "-", plain.ToStored is null, plain.FromStored is null);
            """).ShouldBe("Inner.Value 4 Handle { Inner = Id { Value = 5 } } - x y True - True Name { First = , Rank = 2 } True - 1|2 Id { Value = 3 } - True True");

    /// <summary>
    /// Pairs each way to declare a stored property with the values it leads to.
    /// </summary>
    /// <returns>The declarations, the expression that creates the entity, and its stored values.</returns>
    public static IEnumerable<object[]> Entities()
    {
        const string id = "public readonly record struct Id(int Value); ";
        const string email = """
            public readonly struct Email
            {
                private readonly string _text;
                private Email(string text) => _text = text;
                public static implicit operator string(Email email) => email._text;
                public static implicit operator Email(string text) => new(text);
            }
            """;

        // Values and value objects
        yield return [id + "[OrmEntity] public partial record Item(Id Key, Id? Other, Id? Missing, long? Count);", "new(new(1), new Id(2), null, 3)", "1|2|null|3"];
        yield return ["public record Name(string? First, string? Last); public readonly record struct Size(int Width, int Height); "
            + "[OrmEntity] public partial record Item(Name Full, Name? Nick, Size? Box, Size? None);",
            "new(new(null, \"B\"), null, new Size(0, 0), null)", "null|'B'|null|null|0|0|null|null"];
        yield return ["public record Outer(Inner? First, int Last); public record Inner(int A, string B); "
            + "[OrmEntity] public partial record Item(Outer? All, Outer? None);", "new(new(null, 4), null)", "null|null|4|null|null|null"];
        yield return ["public enum Level : byte { Low, High = 7 } [OrmEntity] public partial record Item(Level One, Level? Two, Level? None);",
            "new(Level.High, Level.High, null)", "High|High|null"];
        yield return ["[OrmEntity] public partial record Item(System.Collections.Generic.Dictionary<string, int> Index, (int A, string B) Pair, object? Any);",
            "new(new() { [\"a\"] = 1 }, (1, \"b\"), 2)", "[[a, 1]]|(1, b)|2"];

        // Casts
        yield return [email + "[OrmEntity] public partial record Item(Email Mail, Email? Backup, Email? None);", "new(\"a\", (Email)\"b\", null)", "'a'|'b'|null"];
        yield return ["public class Base { public string Text = \"\"; public static explicit operator string(Base value) => value.Text; } "
            + "public class Tag : Base { public static explicit operator Tag(in string text) => new() { Text = text }; } "
            + "[OrmEntity] public partial record Item(Tag? First, Tag? None);", "new((Tag)\"x\", null)", "'x'|null"];
        yield return ["public class Route { public string[] Steps = []; public static implicit operator (int, string)(Route r) => (r.Steps.Length, string.Join('-', r.Steps)); "
            + "public static implicit operator Route((int Count, string Path) p) => new() { Steps = p.Path.Split('-') }; } "
            + "[OrmEntity] public partial record Item(Route Way);", "new((2, \"a-b\"))", "(2, a-b)"];
        yield return ["public struct Tags { public string[]? All; public static implicit operator System.Collections.Generic.List<string>(Tags t) => [.. t.All ?? []]; "
            + "public static implicit operator Tags(System.Collections.Generic.List<string> t) => new() { All = [.. t] }; } "
            + "[OrmEntity] public partial record Item(Tags Words, Tags? None);", "new(new Tags { All = [\"a\", \"b\"] }, null)", "['a', 'b']|null"];

        // Collections
        yield return [id + email + "[OrmEntity] public partial record Item(System.Collections.Generic.List<Id> List, Id[] Array, "
            + "System.Collections.Generic.IReadOnlyList<Id?> Gaps, System.Collections.Generic.HashSet<Email> Set, System.Collections.Generic.List<Email>? None);",
            "new([new(1), new(2)], [new(3)], [null, new Id(4)], [\"a\"], null)", "[1, 2]|[3]|[null, 4]|['a']|null"];
        yield return [id + "public record Label(string Text); [OrmEntity] public partial record Item(System.Collections.Immutable.ImmutableArray<Id> Filled, "
            + "System.Collections.Immutable.ImmutableArray<Id>? Unset, Label?[] Labels, System.Collections.Generic.List<System.Collections.Generic.List<int>> Nested);",
            "new([new(1)], default(System.Collections.Immutable.ImmutableArray<Id>), [new(\"a\"), null], [[1, 2], []])", "[1]|null|['a', null]|[[1, 2], []]"];

        // Setters and constructors that only the class itself can use
        yield return ["public abstract class Base<T> where T : struct, System.IComparable<T> { public T Id { get; private set; } protected void Give(T id) => Id = id; } "
            + "[OrmEntity] public sealed partial class Item : Base<int> { private Item(string code) => Code = code; public string Code { get; } "
            + "public int Rank { get; private init; } public static Item New() { var item = new Item(\"c\") { Rank = 2 }; item.Give(1); return item; } }", "Item.New()", "1|'c'|2"];
        yield return ["public class Money { private Money() { } public static Money Of(decimal amount, string currency) => new() { Amount = amount, Currency = currency }; "
            + "public decimal Amount { get; private set; } public string Currency { get; private init; } = \"\"; } "
            + "public struct Range<T> { public T From { get; private set; } public T To { get; init; } public static Range<T> Of(T from, T to) => new() { From = from, To = to }; } "
            + "[OrmEntity] public partial record Item(Money Price, Range<Money>? Offer, Range<int> Days);",
            "new(Money.Of(1.5m, \"EUR\"), Range<Money>.Of(Money.Of(1, \"A\"), Money.Of(2, \"B\")), Range<int>.Of(3, 4))", "1.5|'EUR'|1|'A'|2|'B'|3|4"];
        yield return ["[OrmEntity] public partial class Item { public Item(NoteEntity? note, int id, string text = \"none\") => (Note, Id) = (note, id); "
            + "public int Id { get; } public NoteEntity? Note { get; set; } } [OrmEntity] public partial class NoteEntity { }", "new(new(), 5)", "5"];

        // Required members and several constructors
        yield return ["public class Point { public required int X { get; init; } public required int? Y { get; set; } } [OrmEntity] public partial class Item { public required Point At { get; set; } "
            + "public required string? Text { get; init; } public required NoteEntity? Note { get; set; } } [OrmEntity] public partial class NoteEntity { }",
            "new() { At = new() { X = 1, Y = null }, Text = null, Note = null }", "1|null|null"];
        yield return ["[OrmEntity] public partial class Item { [System.Diagnostics.CodeAnalysis.SetsRequiredMembers] public Item(int id) => Id = id; public required int Id { get; init; } public string? Text { get; set; } }",
            "new(3) { Text = \"a\" }", "3|'a'"];
        yield return ["public class Money { public Money(string text) : this(decimal.Parse(text.Split(' ')[0]), text.Split(' ')[1]) { } public Money(decimal amount, string currency) => (Amount, Currency) = (amount, currency); "
            + "public decimal Amount { get; } public string Currency { get; } public string Text => $\"{Amount} {Currency}\"; } [OrmEntity] public partial record Item(Money Price);",
            "new(new Money(\"2 EUR\"))", "2|'EUR'"];

        // Members that nobody else may use any more
        yield return ["public class Detail { [System.Obsolete(\"Use Text\", true)] public Detail() => Text = \"\"; public Detail(string text) => Text = text; public string Text { get; init; } "
            + "[System.Obsolete(\"Use Text\", true)] public int Old { get; set; } } [OrmEntity] public partial class Item { [System.Obsolete(\"Gone\")] public int First { get; set; } = 1; "
            + "[System.Obsolete(\"Gone\", true)] public int Second { get; private set; } = 2; public Detail Info { get; set; } = new(\"a\"); }", "new()", "1|2|'a'|0"];

        // Names that the generated code uses itself
        yield return ["public record Pair(int value, int values, string item); [OrmEntity] public partial record Item(int value, int values, Pair entity, int index, Pair[] result, int @while);",
            "new(1, 2, new(3, 4, \"x\"), 5, [], 6)", "1|2|3|4|'x'|5|[]|6"];
    }

    private static string Read(string declarations, string body, string imports = "")
    {
        var run = Run($$"""
            using System.Linq;

            using Assimalign.Cohesion.Orm;
            {{imports}}
            {{declarations}}

            public static class Probe
            {
                public static string Read()
                {
                    {{body}}
                }

                private static T Create<T>(object?[] values) where T : class, IOrmEntity<T> => T.Create(values);

                private static object?[] Values<T>(T entity) where T : class, IOrmEntity<T>
                {
                    var values = new object?[T.Members.Count(member => member.StoredType is not null)];
                    T.GetValues(entity, values);
                    return values;
                }

                private static bool[] Known<T>(T entity) where T : class, IOrmEntity<T>
                    => [.. Enumerable.Range(0, Values(entity).Length).Select(index => T.HasValue(entity, index))];

                private static void Set<T>(T entity, int index, object? value) where T : class, IOrmEntity<T> => T.SetValue(entity, index, value);

                private static object? Get<T>(T entity, int index) where T : class, IOrmEntity<T> => T.GetNavigation(entity, index);

                private static void Fill<T>(T entity, int index, object? value) where T : class, IOrmEntity<T> => T.SetNavigation(entity, index, value);

                private static OrmEntityMember Member<T>(string path) where T : class, IOrmEntity<T> => T.Members.Single(member => member.Path == path);

                private static string Text(System.Collections.IEnumerable values) => string.Join("|", values.Cast<object?>().Select(Format));

                private static string Format(object? value) => value switch
                {
                    null => "null",
                    string text => $"'{text}'",
                    System.Collections.IEnumerable list => $"[{string.Join(", ", list.Cast<object?>().Select(Format))}]",
                    System.IFormattable number => number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                    _ => value.ToString()!
                };

                private static string Try(System.Action action)
                {
                    try
                    {
                        action();
                        return "nothing";
                    }
                    catch (System.Exception exception)
                    {
                        return exception.GetType().Name + ": " + exception.Message;
                    }
                }
            }
            """);

        run.Diagnostics.ShouldBeEmpty();
        return Execute<string>(run.Output);
    }
}
