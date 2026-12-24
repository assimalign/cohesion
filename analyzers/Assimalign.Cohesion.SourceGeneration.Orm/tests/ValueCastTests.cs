using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;
using Shouldly;
using Xunit;

using static Assimalign.Cohesion.SourceGeneration.Orm.Tests.EntityGeneratorHarness;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Tests;

/// <summary>
/// Checks that a value has the same storage contract in source and in metadata.
/// </summary>
public sealed class ValueCastTests
{
    private const string displayPrefix = "Cohesion Test [SourceGeneration.Orm] - Generate: ";
    private const string empty = "has no property that can be read and set again; give its properties init setters, or give it casts to and from the type to store, such as string; what another generator writes in this project cannot be seen here";
    private const string outward = "can be cast to string but not from it; declare the other cast in 'V' as well";

    [Theory(DisplayName = displayPrefix + "Should choose a reversible representation for a value in either project")]
    [MemberData(nameof(Values))]
    public void Generate_WithValueCasts_ShouldChooseStorage(string declaration, string type, string expected, bool external)
    {
        byte[]? assembly = external ? Emit(Compile(declaration, "Domain")) : null;
        string entity = $"[Assimalign.Cohesion.Orm.OrmEntity] public partial record Entry({type} X);";

        var run = Run(assembly is null ? declaration + "\n" + entity : entity, "Entry",
            assembly is null ? null : MetadataReference.CreateFromImage(assembly));

        if (expected.StartsWith("COHORM"))
        {
            var diagnostic = run.Diagnostics.Single();
            diagnostic.Id.ShouldBe(expected[..10]);
            diagnostic.GetMessage().ShouldBe(expected[11..]);
            return;
        }

        var (navigations, properties) = run.Read(assembly);
        if (expected == "relationship")
        {
            navigations.ShouldBe(["X"]);
            properties.ShouldBeEmpty();
        }
        else
        {
            navigations.ShouldBeEmpty();
            properties.ShouldBe(expected.Split('|'));
        }
    }

    [Theory(DisplayName = displayPrefix + "Should follow a recursive property when the public constructor and setter can restore it")]
    [InlineData(false, "mark 'V' with [OrmEntity]")]
    [InlineData(true, "list 'V' too with [assembly: OrmEntity(typeof(V))]")]
    public void Generate_WithRestorableRecursiveValue_ShouldRefuseTheCycle(bool external, string advice)
    {
        const string value = """
            public class V
            {
                public V? Parent { get; set; }
                public static implicit operator string(V v) => "";
                public static implicit operator V(string value) => new();
            }
            """;
        const string entity = "[Assimalign.Cohesion.Orm.OrmEntity] public partial record Entry(V X);";

        var run = external ? Run(entity, reference: MetadataReference.CreateFromImage(Emit(Compile(value, "Domain"))))
            : Run(value + entity);

        var diagnostic = run.Diagnostics.Single();
        diagnostic.Id.ShouldBe("COHORM0003");
        diagnostic.GetMessage().ShouldBe($"'Entry.X' cannot be stored as a value, because 'V' contains itself; {advice}, or take 'V' out of it");
    }

    /// <summary>
    /// Pairs the source and assembly forms of each declaration.
    /// </summary>
    /// <returns>The declaration, property type, stored values or diagnostic, and project boundary.</returns>
    public static IEnumerable<object[]> Values()
    {
        foreach (var (declaration, expected, type) in Shapes())
        {
            yield return [declaration, type, expected, false];
            yield return [declaration, type, expected, true];
        }
    }

    private static IEnumerable<(string Declaration, string Expected, string Type)> Shapes()
    {
        const string text = "X: String";
        const string email = """
            public readonly struct V
            {
                private readonly string _value;
                private V(string value) => _value = value;
                public static implicit operator string(V value) => value._value;
                public static implicit operator V(string value) => new(value);
            }
            """;
        const string generic = "public readonly struct Wrap<T> { public static implicit operator T(Wrap<T> v) => default!; public static implicit operator Wrap<T>(T v) => default; }";
        const string list = "System.Collections.Generic.List<string>";
        const string entity = "[Assimalign.Cohesion.Orm.OrmEntity] public partial class U { }";
        const string enumerable = "public class V : System.Collections.IEnumerable { public System.Collections.IEnumerator GetEnumerator() => throw null!; ";
        const string smart = "public class V { private V(int id, string name) { Id = id; Name = name; } public int Id { get; } public string Name { get; } ";
        const string noValue = "COHORM0004 'Entry.X' cannot be stored, because 'V' ";
        const string refused = "COHORM0003 'Entry.X' cannot be stored as a value, because 'V' leads to 'U', which is stored as an entity; take 'U' out of it";
        const string toText = "public static implicit operator string(V v) => \"\";";
        const string fromText = "public static implicit operator V(string v) => default!;";
        string strings = Pair("string");
        string ints = Pair("int");
        string longs = Pair("long");

        yield return (email, text, "V");
        yield return (email, text + "?", "V?");
        yield return (email, "X: String[]?", "System.Collections.Generic.List<V>?");
        yield return (email + " public record Contact(string Name, V Mail, V? Second);", "X.Name: String|X.Mail: String|X.Second: String?", "Contact");
        yield return (email + " public record Owner(V Mail);", text, "Owner");
        yield return ($"public readonly record struct V(string Value) {{ {strings} }}", text, "V");
        yield return ($"public class V {{ private V(string value) => Value = value; public string Value {{ get; }} {Pair("string", "explicit")} }}", text, "V");
        yield return ($"public sealed record V {{ {toText} public static explicit operator V(string v) => new(); }}", text, "V");
        yield return ($"public abstract class V {{ {strings} }}", text, "V");
        yield return ("public class V { public static implicit operator string?(V? v) => null; public static implicit operator V?(string? v) => null; }", text, "V");
        yield return ("public struct V { public static implicit operator string?(V v) => null; public static implicit operator V(string? v) => new(); }", text + "?", "V");
        yield return ("public struct V { public static implicit operator string?(V? v) => null; public static implicit operator V?(string? v) => null; }", text + "?", "V?");
        yield return ("public struct V { public static implicit operator int?(V v) => null; public static implicit operator V(int v) => default; }", "X: Int32?", "V");
        yield return ("public struct V { public static implicit operator string?[]?(V v) => null; public static implicit operator V(string[] v) => default; }", "X: String[]?", "V");

        yield return (Value(toText), noValue + outward, "V");
        yield return (Value(fromText), noValue + "can be cast from string but not to it; declare the other cast in 'V' as well", "V");
        yield return (Value(toText + " public static implicit operator V(int v) => default;"), noValue + outward, "V");
        yield return (Value("public static implicit operator string?(V v) => null; " + ints), "X: Int32", "V");
        yield return (Value(strings + ints), Ambiguous("string and int"), "V");
        yield return (Value(longs + ints), Ambiguous("long and int"), "V");
        yield return (Value(longs + " public static implicit operator V(int v) => default;"), "X: Int64", "V");
        yield return (Value(strings + Pair("System.ReadOnlySpan<char>")), text, "V");
        yield return (Value(Pair("System.ReadOnlySpan<char>")), noValue + empty, "V");
        yield return (Value(Pair("byte[]")), "X: Byte[]", "V");
        yield return ("public enum Color { Red } " + Value(Pair("Color")), "X: Color", "V");
        yield return (Value(Pair(list)), "X: String[]", "V");
        yield return (Value(Pair("nint")), "X: IntPtr", "V");
        yield return (Value(Pair("int", "explicit") + Pair("int", "explicit", "checked ")), "X: Int32", "V");
        yield return (Value("public static implicit operator (int A, string B)(V v) => default; public static implicit operator V((int, string) v) => new();"), "X: ValueTuple`2", "V");
        yield return (Value("public static implicit operator string(in V v) => \"\"; public static implicit operator V(in string v) => default;"), text, "V");
        yield return ("#nullable disable\n" + Value(strings) + "\n#nullable restore", text, "V");

        yield return ($"public readonly record struct V(int Value) {{ {strings}{ints} }}", "X: Int32", "V");
        yield return ($"public readonly record struct V(System.Guid Value) {{ {strings}{Pair("System.Guid")} }}", "X: Guid", "V");
        yield return ($"public readonly record struct V(System.Guid Value) {{ {strings} }}", "X: Guid", "V");
        yield return ($"public class V {{ public V(System.Guid value) => Value = value; public System.Guid Value {{ get; }} {strings} }}", "X: Guid", "V");
        yield return ($"public class V {{ public int Value {{ get; private set; }} {strings} }}", text, "V");
        yield return ("public readonly record struct V(System.Guid Value) { public static implicit operator System.Guid(V v) => v.Value; }", "X: Guid", "V");
        yield return ($"public class V {{ public int Value {{ get; private set; }} {strings}{ints} }}", "X: Int32", "V");
        yield return ($"public class V {{ private V(int value) => Value = value; public int Value {{ get; }} {strings}{ints} }}", "X: Int32", "V");
        yield return ($"public class V {{ public int Value => 1; {strings}{ints} }}", Ambiguous("string and int"), "V");
        yield return ($"public class V {{ public string? Label {{ get; set; }} {strings} }}", text + "?", "V");
        yield return ($"public class V {{ public string? Label {{ get; set; }} public int Value {{ get; }} {strings} }}", text, "V");
        yield return ($"public class V {{ public int Value {{ get; init; }} public int Count => 1; {strings} }}", "X: Int32", "V");
        yield return ("""
            public sealed class Email
            {
                private readonly string _value;
                public Email(string value) => _value = value;
                public bool IsVerified { get; set; }
                public static implicit operator string(Email email) => email._value;
                public static implicit operator Email(string value) => new(value);
            }
            """, text, "Email");
        yield return ("""
            public struct Email
            {
                private readonly string _value;
                private Email(string value) => _value = value;
                public bool IsVerified { get; set; }
                public static implicit operator string(Email email) => email._value;
                public static implicit operator Email(string value) => new(value);
            }
            """, text, "Email");
        yield return ($"public struct V {{ public static int Count; public bool Flag {{ get; set; }} {strings} }}", "X: Boolean", "V");
        yield return ($"public abstract class V {{ public V() {{ }} public int Id {{ get; set; }} {strings} }}", text, "V");
        yield return ($"public class V {{ private V() {{ }} public int Id {{ get; set; }} {strings} }}", text, "V");
        yield return ($"public class V {{ public V(string id) {{ }} public int Id {{ get; set; }} {strings} }}", text, "V");
        yield return ($$"""
            public class V
            {
                public V(int first) => First = first;
                public V(long last) => Last = last;
                public int First { get; }
                public long Last { get; }
                {{strings}}
            }
            """, text, "V");
        yield return ($$"""
            public class V
            {
                public V(int first) => First = first;
                public V(int first, long LAST, bool optional = false) : this(first) => Last = LAST;
                public int First { get; }
                public long Last { get; }
                public bool Active { get; init; }
                {{strings}}
            }
            """, "X.First: Int32|X.Last: Int64|X.Active: Boolean", "V");
        yield return (smart + ints + "}", "X: Int32", "V");
        yield return (smart + ints + strings + "}", Ambiguous("int and string"), "V");
        yield return (smart + strings + "}", text, "V");
        foreach (var casts in new[] { strings, Pair("decimal") })
        {
            yield return ($"public record V(decimal Amount, string Currency) {{ {casts} }}", "X.Amount: Decimal|X.Currency: String", "V");
        }

        foreach (string currency in new[] { "_currency", "_currency ?? \"EUR\"" })
        {
            yield return ($$"""
                public readonly struct V
                {
                    private readonly decimal _amount;
                    private readonly string _currency;
                    public V(decimal amount, string currency) => (_amount, _currency) = (amount, currency);
                    public decimal Amount => _amount;
                    public string Currency => {{currency}};
                    {{Pair("decimal")}}
                }
                """, "X.Amount: Decimal|X.Currency: String", "V");
        }

        yield return ($$"""
            public readonly struct V
            {
                private readonly System.Guid _value;
                public V(System.Guid value) => _value = value;
                public System.Guid Value => _value;
                {{Pair("System.Guid")}} {{strings}}
            }
            """, "X: Guid", "V");
        yield return ($$"""
            public record struct V(decimal Amount, string Currency)
            {
                private readonly int _precision = 2;
                public int Precision => _precision;
                {{Pair("decimal")}}
            }
            """, "X.Amount: Decimal|X.Currency: String", "V");
        yield return ($$"""
            public sealed class V
            {
                private readonly string _value;
                public V(string value) => _value = value;
                public string Value => _value;
                public bool IsVerified { get; set; }
                {{strings}}
            }
            """, "X.Value: String|X.IsVerified: Boolean", "V");
        yield return ($$"""
            public readonly struct V
            {
                private readonly long _ticks;
                public V(long ticks) => _ticks = ticks;
                public V(System.DateTime date) => _ticks = date.Ticks;
                public long Ticks => _ticks;
                public System.DateTime Date => new(_ticks);
                {{longs}}
            }
            """, "X: Int64", "V");
        yield return ("""
            public struct Email
            {
                private readonly string _value;
                public Email(string text = "") => _value = text;
                public bool IsVerified { get; set; }
                public static implicit operator string(Email email) => email._value;
                public static implicit operator Email(string text) => new(text);
            }
            """, text, "Email");
        yield return ($"public class V : {list} {{ {strings} }}", text, "V");
        yield return ($$"""
            public record V(string Value) : System.Collections.Generic.IEnumerable<char>
            {
                public System.Collections.Generic.IEnumerator<char> GetEnumerator() => throw null!;
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                {{Pair("int")}}
            }
            """, "X: Int32", "V");
        const string abstractValue = "is abstract, so its values cannot be restored; make it an entity, or give it casts to and from the type to store, such as string";
        yield return ("public abstract class V { public int Number { get; set; } }", noValue + abstractValue, "V");
        yield return ("public interface V { int Number { get; set; } }",
            noValue + "is an interface, so its values cannot be restored; declare the property as a class or struct", "V");
        yield return ("namespace System { public struct Ulid { public static implicit operator Guid(Ulid u) => default; } } "
            + Value(Pair("System.Ulid")), "X: Ulid", "V");
        yield return ("namespace System { public struct Size { public static implicit operator Size(long n) => default; "
            + "public static implicit operator long(Size s) => default; } } " + Value(Pair("System.Size")), noValue + empty, "V");

        yield return (enumerable + strings + "}", text, "V");
        yield return (enumerable + strings + Pair("string[]") + "}", Ambiguous("string and string[]"), "V");
        yield return ("public class Base<T> { public static implicit operator T(Base<T> v) => default!; } public class V : Base<string> { " + fromText + " }", text, "V");
        yield return ("public abstract record Base<T>(T Value) { public static implicit operator T(Base<T> v) => v.Value; } public record V : Base<string> { private V(string v) : base(v) { } " + fromText + " }", text, "V");
        yield return ("public class Base { public static implicit operator string(Base v) => \"\"; public static implicit operator Base(string v) => new(); } public class V : Base { }", noValue + outward, "V");
        yield return ("public interface IValue<T> where T : IValue<T> { static abstract implicit operator string(T v); static abstract implicit operator T(string v); } public struct V : IValue<V> { " + strings + " }", text, "V");
        yield return (generic, text, "Wrap<string>");
        yield return (generic + email, noValue.Replace("'V'", "'Wrap'") + empty, "Wrap<V>");
        yield return ("public struct V<T> { public static implicit operator System.Guid(V<T> v) => default; public static implicit operator V<T>(System.Guid value) => default; }", "X: Guid", "V<int>");
        yield return ("public record Mail(string Address); " + Value(Pair("Mail")), noValue + empty, "V");

        yield return (entity + "public interface V { U? Owner { get; set; } }", refused, "V");
        yield return (entity + Value("public U? User { get; set; }" + strings), refused, "V");
        yield return (entity + Value("public System.Collections.Generic.List<U>? Users { get; set; }" + strings), refused, "V");
        yield return (entity + $"public class V {{ private V() {{ }} public U? User {{ get; set; }} {strings} }}", text, "V");
        yield return (entity + $"public class V {{ private V() {{ }} public U? User {{ get; set; }} {strings} }} public record Outer(V Inner);", text, "Outer");
        yield return (entity + $"public class V {{ private V() {{ }} public U? User {{ get; set; }} {strings} }}", "X: String[]", "V[]");
        yield return (entity + Value(Pair("System.Collections.Generic.List<U>")), "COHORM0003 'Entry.X' cannot be stored as a value, because 'U' is an entity; declare it as U? or List<U>?", "V");
        yield return ($"[Assimalign.Cohesion.Orm.OrmEntity] public partial class V {{ {strings} }}",
            "COHORM0003 'Entry.X' cannot be stored as a value, because 'V' is an entity; declare it as V? or List<V>?", "V[]");
        yield return ($"public class V {{ public V? Parent => null; {strings} }}", text, "V");
        yield return ($"[Assimalign.Cohesion.Orm.OrmEntity] public partial class V {{ {strings} }}", "relationship", "V?");
        yield return ("namespace System.IO { " + Value("public int Id { get; set; } " + strings) + " }", text, "System.IO.V");
        yield return ("namespace System { " + Value(longs) + " }", "X: Int64", "System.V");
        yield return ("namespace System { " + Value("public static implicit operator System.Guid(V v) => default;") + " }", "X: V", "System.V");
        yield return ("namespace System { " + Value(strings + ints) + " }", "X: V", "System.V");

        static string Value(string body) => $"public struct V {{ {body} }}";
        static string Pair(string type, string kind = "implicit", string modifier = "")
            => $"public static {kind} operator {modifier}{type}(V v) => default!; public static {kind} operator {modifier}V({type} v) => default!; ";
        static string Ambiguous(string names) => noValue + $"can be cast to and from {names}; keep the casts of one of them, give 'V' a single automatic property of the type to store, or declare the property as one of them";
    }
}
