using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using static Assimalign.Cohesion.SourceGeneration.Orm.Internal.Symbols;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

/// <summary>
/// Writes how an entity is created from its stored values, and how it is read and changed.
/// </summary>
internal sealed class AccessWriter
{
    private const string helpers = "OrmEntityAccess";
    private const string initialValues = "_ormInitialValues";
    private const string linq = "global::System.Linq.Enumerable";
    private const string unsafeAccessor = "global::System.Runtime.CompilerServices.UnsafeAccessor";

    private readonly INamedTypeSymbol _entity;
    private readonly EntityReader.Description _description;
    private readonly Compilation _compilation;
    private readonly string _type;
    private readonly string _contract;
    private readonly List<(Part Part, int Index)> _unknown = [];
    private readonly Dictionary<ISymbol, string> _names = new(SymbolEqualityComparer.Default);
    private readonly List<string> _helpers = [];
    private readonly bool _isObsolete;
    private int _variables;

    public AccessWriter(INamedTypeSymbol entity, Model? model, EntityReader.Description description, Compilation compilation, string contract)
    {
        _entity = entity;
        _description = description;
        _compilation = compilation;
        _type = FullName(entity);
        _contract = contract;
        _isObsolete = description.Navigations.Any(IsObsolete) || description.Parts.Any(UsesObsolete);

        // The cast that the application wrote is the only one that knows what it sets.
        if (model is { ToEntity.IsGenerated: true, IsAbstract: false })
        {
            _unknown.AddRange(Index(description.Parts).Where(item =>
                !model.Members.Exists(member => member.Name == item.Part.Property.Name && member.CanSetEntity)));
        }
    }

    /// <summary>
    /// Writes the constructor calls that describe the stored values.
    /// </summary>
    /// <returns>The text of each row, which can have several lines.</returns>
    public IEnumerable<string> GetRows() => _description.Parts.SelectMany(part => GetRows(part, ""));

    /// <summary>
    /// Writes the statement that remembers what an entity had before the application could set anything the model lacks.
    /// </summary>
    /// <returns>The statement for the variable <c>entity</c>, or null when the model has every value.</returns>
    public string? RememberInitialValues() => _unknown.Count == 0 ? null
        : $"entity.{initialValues} = [{string.Join(", ", _unknown.SelectMany(item => Take(item.Part, "entity")))}];";

    /// <summary>
    /// Writes the attribute of a member that reads or sets properties, if it needs one.
    /// </summary>
    /// <param name="line">Writes a line of the generated file.</param>
    public void WriteMark(Action<string> line)
    {
        // Only a member that is obsolete itself can still use one that others may no longer use.
        if (_isObsolete)
        {
            line("[global::System.Obsolete]");
        }
    }

    public void Write(Action<string> line)
    {
        WriteCreate(line);
        WriteGetValues(line);
        WriteHasValue(line);
        WriteSetValue(line);
        WriteNavigations(line);
        if (_helpers.Count > 0)
        {
            WriteStart(line);
            line($"private static class {helpers}");
            line("{");
            for (int i = 0; i < _helpers.Count; i++)
            {
                if (i > 0)
                {
                    line("");
                }

                foreach (string text in _helpers[i].Split('\n'))
                {
                    line("    " + text);
                }
            }

            line("}");
        }
    }

    private void WriteStart(Action<string> line)
    {
        line("");
        WriteMark(line);
    }

    private void WriteCreate(Action<string> line)
    {
        WriteStart(line);
        string header = $"static {_type} {_contract}.Create(global::System.ReadOnlySpan<object?> values)";
        if (_description.Constructor is not { } constructor)
        {
            line(header + (_entity.IsAbstract ? $" => {Refuse(string.Format(ErrorMessages.AbstractEntity, _entity.Name))};" : " => throw null!;"));
            return;
        }

        var values = Index(_description.Parts).Select(item => (item.Part.Property,
            Give(item.Part.Shape, item.Part.Property.Type, item.Part.IsRequired, Leaves("values", item.Index, item.Part.Shape.Count)))).ToList();
        // An initial list would say that the relationship was loaded and is empty.
        values.AddRange(_description.Navigations.Select(static navigation => (navigation, "null!")));
        foreach (string text in Create(_entity, constructor, values, "entity", header))
        {
            line(text);
        }
    }

    private void WriteGetValues(Action<string> line)
    {
        WriteStart(line);
        line($"static void {_contract}.GetValues({_type} entity, global::System.Span<object?> values)");
        line("{");
        int index = 0;
        foreach (string value in _description.Parts.SelectMany(part => Take(part, "entity")))
        {
            line($"    values[{index++}] = {value};");
        }

        line("}");
    }

    private void WriteHasValue(Action<string> line)
    {
        WriteStart(line);
        string header = $"static bool {_contract}.HasValue({_type} entity, int index) => ";
        if (_unknown.Count == 0)
        {
            line(header + "true;");
            return;
        }

        line($"{header}entity.{initialValues} is not {{ }} initial || index switch");
        line("{");
        int position = 0;
        foreach (var (part, first) in _unknown)
        {
            // Setting a value object sets all of its values, also those that are the same as before.
            string indexes = string.Join(" or ", Enumerable.Range(first, part.Shape.Count));
            var comparisons = Take(part, "entity").Select(value =>
                $"global::System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(initial[{position++}], {value})");
            line($"    {indexes} => !({string.Join(" && ", comparisons)}),");
        }

        line("    _ => true,");
        line("};");
        line("");
        line($"private object?[]? {initialValues};");
    }

    private void WriteSetValue(Action<string> line)
    {
        var cases = new List<string>();
        foreach (var (part, index) in Index(_description.Parts))
        {
            if (part.Shape.Stored is not null && Accessor(part.Property, static property => property.SetMethod) is { } setter)
            {
                cases.Add($"case {index}: {Set(setter, "entity", Give(part.Shape, part.Property.Type, part.IsRequired, ["value"]))} break;");
            }
        }

        WriteStart(line);
        WriteSwitch(line, $"static void {_contract}.SetValue({_type} entity, int index, object? value)", cases,
            Refuse(string.Format(ErrorMessages.FixedValue, _entity.Name)));
    }

    private void WriteNavigations(Action<string> line)
    {
        const string outside = "throw new global::System.ArgumentOutOfRangeException(nameof(index))";
        var navigations = _description.Navigations;
        string header = $"static object? {_contract}.GetNavigation({_type} entity, int index) =>";
        WriteStart(line);
        if (navigations.Count == 0)
        {
            line($"{header} {outside};");
        }
        else
        {
            line(header + " index switch");
            line("{");
            for (int i = 0; i < navigations.Count; i++)
            {
                line($"    {i} => entity.{Identifier(navigations[i].Name)},");
            }

            line($"    _ => {outside},");
            line("};");
        }

        WriteStart(line);
        WriteSwitch(line, $"static void {_contract}.SetNavigation({_type} entity, int index, object? value)",
            [.. navigations.Select((navigation, i) => $"case {i}: {Set(Accessor(navigation, static property => property.SetMethod)!, "entity", $"({FullName(navigation.Type)})value!")} break;")],
            outside);
    }

    private static void WriteSwitch(Action<string> line, string header, List<string> cases, string otherwise)
    {
        if (cases.Count == 0)
        {
            line($"{header} => {otherwise};");
            return;
        }

        line(header);
        line("{");
        line("    switch (index)");
        line("    {");
        foreach (string text in cases)
        {
            line("        " + text);
        }

        line($"        default: {otherwise};");
        line("    }");
        line("}");
    }

    private IEnumerable<string> GetRows(Part part, string prefix)
    {
        var shape = part.Shape;
        string path = prefix + part.Property.Name;
        string type = FullName(shape.Type);
        string row = $"new({SymbolDisplay.FormatLiteral(path, quote: true)}, typeof({type}), "
            + $"{(shape.Stored is null ? "null" : $"typeof({FullName(shape.Stored)})")}, {(part.IsRequired && shape.IsRequired ? "true" : "false")})";
        if (shape.IsPlain)
        {
            return [row];
        }

        row += "\n{\n";
        if (shape.Stored is null)
        {
            string value = Give(shape, part.Property.Type, part.IsRequired, Leaves("values", 0, shape.Count));
            row += $"    FromStored = static value =>\n    {{\n        var values = (object?[])value!;\n        return {value};\n    }},\n}}";
            return shape.Parts.SelectMany(member => GetRows(member, path + ".")).Prepend(row);
        }

        if (GetStoredPath(shape) is { } stored)
        {
            row += $"    StoredPath = {SymbolDisplay.FormatLiteral(stored, quote: true)},\n";
        }

        row += $"    ToStored = static value => {Take(shape, $"(({type})value)", nullable: false, chained: false).Single()},\n";
        return [row + $"    FromStored = static value => {Give(shape, part.Property.Type, part.IsRequired, ["value"])},\n}}"];
    }

    // The way through the properties of a wrapper ends where a cast or a collection changes the value.
    private static string? GetStoredPath(Shape shape)
    {
        var names = new List<string>();
        for (; shape.Parts.Count == 1; shape = shape.Parts[0].Shape)
        {
            names.Add(shape.Parts[0].Property.Name);
        }

        return names.Count > 0 && shape.IsPlain ? string.Join(".", names) : null;
    }

    private IEnumerable<string> Take(Part part, string owner)
        => Take(part.Shape, $"{owner}.{Identifier(part.Property.Name)}", CanBeNull(part.Property.Type), chained: false);

    // Nothing behind ?. is read when the value is null, so only the last step has to look at the steps before it.
    private IEnumerable<string> Take(Shape shape, string value, bool nullable, bool chained)
        => shape.Parts.Count == 0 ? [TakeSingle(shape, value, nullable || chained)]
            : shape.Parts.SelectMany(part => Take(part.Shape, $"{value}{(nullable ? "?" : "")}.{Identifier(part.Property.Name)}",
                CanBeNull(part.Property.Type), nullable || chained));

    private string TakeSingle(Shape shape, string value, bool nullable)
    {
        if (shape.IsPlain)
        {
            return value;
        }

        // An immutable array has a default without elements, and reading it throws.
        bool immutable = shape.Type.OriginalDefinition.ToDisplayString() == "System.Collections.Immutable.ImmutableArray<T>";
        string present = value;
        if (nullable || immutable)
        {
            present = $"value{++_variables}";
        }

        string result;
        if (shape.To is { } to)
        {
            result = TakeSingle(shape.Inner!, $"({FullName(to.ReturnType)}){present}", CanBeNull(to.ReturnType));
        }
        else
        {
            result = $"{linq}.ToArray({Convert(present, ((IArrayTypeSymbol)shape.Stored!).ElementType, shape.Inner!, item =>
                Take(shape.Inner!, item, CanBeNull(shape.Element!), chained: false).Single())})";
        }

        return present == value ? result : $"{value} is {(immutable ? "{ IsDefault: false }" : "{ }")} {present} ? {result} : null";
    }

    private string Give(Shape shape, ITypeSymbol declared, bool required, IReadOnlyList<string> values)
    {
        string type = FullName(declared);
        if (shape.IsPlain)
        {
            return $"({type}){values[0]}!";
        }

        string result = Give(shape, values);
        return required ? result : $"{string.Join(" && ", values.Select(static value => value + " is null"))} ? default({type}) : {result}";
    }

    private string Give(Shape shape, IReadOnlyList<string> values)
    {
        string type = FullName(shape.Type);
        if (shape.From is { } from)
        {
            var parameter = from.Parameters[0].Type;
            string value = Give(shape.Inner!, parameter, !AllowsNull(parameter), values);
            // The operator can return Nullable<T>, and that result still has to become a T.
            string result = CanBeNull(shape.Type) || !CanBeNull(from.ReturnType) ? "" : $"({FullName(from.ReturnType)})";
            return $"({type}){result}{(shape.Inner!.IsPlain ? value : $"({value})")}";
        }

        if (shape.Element is { } element)
        {
            string items = Convert($"({FullName(shape.Stored!)}){values[0]}!", element, shape.Inner!, item =>
                Give(shape.Inner!, element, !CanBeNull(element), [item]));
            return shape.Type is IArrayTypeSymbol ? $"{linq}.ToArray({items})" : $"({type})[.. {items}]";
        }

        int index = 0;
        var members = new List<(IPropertySymbol Property, string Value)>();
        foreach (var part in shape.Parts)
        {
            var own = values.Skip(index).Take(part.Shape.Count).ToList();
            members.Add((part.Property, Give(part.Shape, part.Property.Type, part.IsRequired, own)));
            index += own.Count;
        }

        // A value that needs more than one statement is created by a method.
        var plan = Plan((INamedTypeSymbol)shape.Type, shape.Constructor!, members, "result");
        if (plan.Later.Count == 0)
        {
            return plan.Creation + (plan.Initial.Count == 0 ? "" : $" {{ {string.Join(", ", plan.Initial)} }}");
        }

        if (!_names.TryGetValue(shape.Type, out string? name))
        {
            _names.Add(shape.Type, name = $"New{_names.Count + 1}");
            var parameters = members.Select(static (member, i) => (member.Property, Value: $"value{i + 1}")).ToList();
            string header = $"internal static {type} {name}({string.Join(", ", parameters.Select(static item => $"{FullName(item.Property.Type)} {item.Value}"))})";
            _helpers.Add(string.Join("\n", Create((INamedTypeSymbol)shape.Type, shape.Constructor!, parameters, "result", header)));
        }

        return $"{helpers}.{name}({string.Join(", ", members.Select(static member => member.Value))})";
    }

    private string Convert(string items, ITypeSymbol result, Shape inner, Func<string, string> convert)
    {
        if (inner.IsPlain)
        {
            return items;
        }

        string item = $"item{++_variables}";
        return $"{linq}.Select({items}, static {item} => ({FullName(result)})({convert(item)}))";
    }

    private IEnumerable<string> Create(INamedTypeSymbol type, IMethodSymbol constructor,
        IReadOnlyList<(IPropertySymbol Property, string Value)> values, string variable, string header)
    {
        var plan = Plan(type, constructor, values, variable);
        bool expression = plan.Later.Count == 0;
        string indent = expression ? "" : "    ";
        if (!expression)
        {
            yield return header;
            yield return "{";
        }

        string creation = expression ? $"{header} => {plan.Creation}" : $"    var {variable} = {plan.Creation}";
        yield return plan.Initial.Count == 0 ? creation + ";" : creation;
        if (plan.Initial.Count > 0)
        {
            yield return indent + "{";
            foreach (string initial in plan.Initial)
            {
                yield return $"{indent}    {initial},";
            }

            yield return indent + "};";
        }

        if (!expression)
        {
            foreach (string later in plan.Later)
            {
                yield return "    " + later;
            }

            yield return $"    return {variable};";
            yield return "}";
        }
    }

    // What an initializer cannot set, because this class cannot call the setter, follows in statements.
    private (string Creation, List<string> Initial, List<string> Later) Plan(INamedTypeSymbol type, IMethodSymbol constructor,
        IReadOnlyList<(IPropertySymbol Property, string Value)> values, string variable)
    {
        bool reachable = _compilation.IsSymbolAccessibleWithin(constructor, _entity);
        bool requires = reachable && !SetsRequired(constructor);
        var arguments = new List<string>();
        var taken = new HashSet<string>();
        foreach (var parameter in constructor.Parameters)
        {
            var (property, value) = values.FirstOrDefault(item => Matches(parameter, item.Property));
            if (property is not null)
            {
                taken.Add(property.Name);
                value = Same(parameter.Type, property.Type) && value != "null!" ? value : $"({FullName(parameter.Type)})({value})";
            }
            else if (parameter.IsOptional && reachable)
            {
                continue;
            }
            else
            {
                value = parameter is { HasExplicitDefaultValue: true, ExplicitDefaultValue: { } initial }
                    ? $"({FullName(parameter.Type)})({SymbolDisplay.FormatPrimitive(initial, quoteStrings: true, useHexadecimalNumbers: false)})"
                    // The compiler reports the missing type where the application names it.
                    : HasError(parameter.Type) ? "default!" : $"default({FullName(parameter.Type)})!";
            }

            arguments.Add(reachable ? $"{Identifier(parameter.Name)}: {value}" : value);
        }

        var initials = new List<string>();
        var later = new List<string>();
        var set = new HashSet<string>();
        foreach (var (property, value) in values)
        {
            if (taken.Contains(property.Name) && !(requires && property.IsRequired))
            {
                continue;
            }

            var setter = Accessor(property, static item => item.SetMethod)!;
            if (reachable && _compilation.IsSymbolAccessibleWithin(setter, _entity, type))
            {
                initials.Add($"{Identifier(property.Name)} = {value}");
                set.Add(property.Name);
            }
            else
            {
                later.Add(Set(setter, variable, value, type));
            }
        }

        if (requires)
        {
            initials.AddRange(Required(type).Where(member => set.Add(member.Name)).Select(static member => $"{Identifier(member.Name)} = default!"));
        }

        string creation = reachable ? $"new {FullName(type)}" : $"{helpers}.{Reach(constructor)}";
        return ($"{creation}({string.Join(", ", arguments)})", initials, later);
    }

    private string Set(IMethodSymbol setter, string target, string value, ITypeSymbol? type = null)
        => !setter.IsInitOnly && _compilation.IsSymbolAccessibleWithin(setter, _entity, type ?? _entity)
            ? $"{target}.{Identifier(setter.AssociatedSymbol!.Name)} = {value};"
            : $"{helpers}.{Reach(setter)}({(setter.ContainingType.IsValueType ? "ref " : "")}{target}, {value});";

    // The runtime binds such a method to one that this class is not allowed to call. NativeAOT does it while it compiles.
    private string Reach(IMethodSymbol method)
    {
        var definition = method.OriginalDefinition;
        var type = definition.ContainingType;
        var parameters = Arguments(type).Cast<ITypeParameterSymbol>().ToList();
        if (!_names.TryGetValue(definition, out string? name))
        {
            bool creates = method.MethodKind == MethodKind.Constructor;
            _names.Add(definition, name = $"{(creates ? "Create" : "Set")}{_names.Count + 1}");
            var own = definition.Parameters.Select(static parameter => $"{Modifier(parameter)}{FullName(parameter.Type)} {Identifier(parameter.Name)}");
            string signature = creates
                ? $"[{unsafeAccessor}({unsafeAccessor}Kind.Constructor)]\ninternal static extern {FullName(type)}"
                : $"[{unsafeAccessor}({unsafeAccessor}Kind.Method, Name = \"{method.Name}\")]\ninternal static extern void";
            signature += $" {(parameters.Count == 0 ? name : "Call")}({string.Join(", ", creates ? own : own.Prepend($"{(type.IsValueType ? "ref " : "")}{FullName(type)} target"))});";

            // The method has to sit in a class with the type parameters of the type that it reaches into.
            _helpers.Add(parameters.Count == 0 ? signature : $"internal static class {name}<{string.Join(", ", parameters.Select(static parameter => Identifier(parameter.Name)))}>"
                + $"{string.Concat(parameters.Select(Constrain))}\n{{\n    {signature.Replace("\n", "\n    ")}\n}}");
        }

        return parameters.Count == 0 ? name : $"{name}<{string.Join(", ", Arguments(method.ContainingType).Select(FullName))}>.Call";

        static string Modifier(IParameterSymbol parameter) => parameter.RefKind switch
        {
            RefKind.In => "in ",
            RefKind.RefReadOnlyParameter => "ref readonly ",
            _ => ""
        };

        static string Constrain(ITypeParameterSymbol parameter)
        {
            List<string> constraints = parameter switch
            {
                { HasUnmanagedTypeConstraint: true } => ["unmanaged"],
                { HasValueTypeConstraint: true } => ["struct"],
                { HasReferenceTypeConstraint: true } => ["class"],
                { HasNotNullConstraint: true } => ["notnull"],
                _ => []
            };
            constraints.AddRange(parameter.ConstraintTypes.Select(FullName));
            if (parameter.HasConstructorConstraint)
            {
                constraints.Add("new()");
            }

            return constraints.Count == 0 ? "" : $" where {Identifier(parameter.Name)} : {string.Join(", ", constraints)}";
        }
    }

    private static bool UsesObsolete(Part part) => IsObsolete(part.Property) || part.Shape.Parts.Any(UsesObsolete);

    private static string Refuse(string message)
        => $"throw new global::System.NotSupportedException({SymbolDisplay.FormatLiteral(message, quote: true)})";

    private static List<string> Leaves(string array, int first, int count)
        => [.. Enumerable.Range(first, count).Select(index => $"{array}[{index}]")];

    private static IEnumerable<(Part Part, int Index)> Index(IEnumerable<Part> parts)
    {
        int index = 0;
        foreach (var part in parts)
        {
            yield return (part, index);
            index += part.Shape.Count;
        }
    }
}
