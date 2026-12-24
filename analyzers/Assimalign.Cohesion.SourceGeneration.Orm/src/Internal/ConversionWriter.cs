using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using static Assimalign.Cohesion.SourceGeneration.Orm.Internal.Symbols;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Internal;

internal static class ConversionWriter
{
    private const string dictionary = "global::System.Collections.Generic.Dictionary<object, object>";

    public static void Write(Model model, bool toModel, AccessWriter access, Action<string> line)
    {
        string input = toModel ? "entity" : "model";
        string output = toModel ? "model" : "entity";
        string method = toModel ? "CastToModel" : "CastToEntity";
        string source = toModel ? model.EntityType : FullName(model.Type);
        string target = ResultType(model);
        string annotation = $"[return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof({input}))]";
        var cast = model.GetCast(toModel);
        bool tracks = Share(model);

        if (cast.IsGenerated)
        {
            line("");
            line(annotation);
            line($"public static implicit operator {target}?({source}? {input})" + (model.Invalid ? " => throw null!;" : ""));
            if (tracks)
            {
                line($"    => {method}({input}, new {dictionary}(global::System.Collections.Generic.ReferenceEqualityComparer.Instance));");
                line("");
                line(annotation);
                line($"internal static {target}? {method}({source}? {input}, {dictionary} seen)");
            }

            if (!model.Invalid)
            {
                Body();
            }
        }

        // Going directly to each ancestor avoids two equally good conversions through the two hierarchies.
        if (toModel)
        {
            foreach (var parent in model.Parents())
            {
                if (model.Own is null || !model.HasOperator(parent.Type, model.Own))
                {
                    line("");
                    line(annotation);
                    line($"public static implicit operator {FullName(parent.Type)}?({source}? entity) => {Convert("entity", target)};");
                }
            }
        }

        string ResultType(Model item) => toModel ? FullName(item.Type) : item.EntityType;
        bool Share(Model item) => item.GetCast(toModel).Tracks && !item.Invalid;

        // Even the null branch of a conditional could invoke an application conversion without the explicit cast.
        static string Convert(string value, string type) => $"{value} is null ? null : ({type}){value}";

        void Body()
        {
            line("{");
            line($"    if ({input} is null)");
            line("    {");
            line("        return null;");
            line("    }");
            line("");

            if (tracks)
            {
                line($"    if (seen.TryGetValue({input}, out var known))");
                line("    {");
                line($"        return ({target})known;");
                line("    }");
                line("");
            }

            int index = 0;
            foreach (var child in model.Children.Where(static child => !child.Invalid))
            {
                string name = $"derived{++index}";
                string call = Share(child) ? $"{child.EntityType}.{method}({name}, seen)" : $"({ResultType(child)}){name}";
                line($"    if ({input} is {(toModel ? child.EntityType : FullName(child.Type))} {name})");
                line("    {");
                line($"        return {call};");
                line("    }");
                line("");
            }

            if (model.IsAbstract)
            {
                ThrowUnknown("    ");
            }
            else
            {
                if (!toModel && !model.Type.IsSealed && (model.Base is not null || model.Children.Count > 0))
                {
                    line($"    if (model.GetType() != typeof({source}))");
                    line("    {");
                    ThrowUnknown("        ");
                    line("    }");
                    line("");
                }

                Create();
            }

            line("}");
        }

        void ThrowUnknown(string indent)
        {
            string message = toModel ? ErrorMessages.EntityWithoutModel : ErrorMessages.ModelNotListed;
            string arguments = toModel ? "entity.GetType()" : "model.GetType(), model.GetType().Name";
            line($"{indent}throw new global::System.InvalidOperationException(string.Format(global::System.Globalization.CultureInfo.CurrentCulture,");
            line($"{indent}    {SymbolDisplay.FormatLiteral(message, quote: true)}, {arguments}));");
        }

        void Create()
        {
            var later = new List<Model.Member>();
            string arguments = toModel ? string.Join(", ", model.Members.Where(static member => member.Parameter is not null)
                .Select(Argument)) : "";
            string? remember = toModel ? null : access.RememberInitialValues();
            string creation = $"    {(tracks || remember is not null ? $"var {output} =" : "return")} new {target}({arguments})";
            bool initialized = false;
            foreach (var member in model.Members)
            {
                if (toModel ? !member.CanSet : !member.CanSetEntity)
                {
                    continue;
                }

                bool required = toModel ? member.Property.IsRequired && !model.SetsRequired : member.OnEntity!.IsRequired;
                bool deferred = Deferred(member);
                if (deferred)
                {
                    later.Add(member);
                }

                if (required || !deferred && (!toModel || member.Parameter is null))
                {
                    if (!initialized)
                    {
                        line(creation);
                        line("    {");
                        initialized = true;
                    }

                    line($"        {Identifier(member.Name)} = {(deferred ? Placeholder(member) : Value(member))},");
                }
            }

            line(initialized ? "    };" : creation + ";");
            if (tracks)
            {
                line($"    seen.Add({input}, {output});");
                foreach (var member in later)
                {
                    line($"    {output}.{Identifier(member.Name)} = {Value(member)};");
                }
            }

            if (remember is not null)
            {
                line("    " + remember);
            }

            if (tracks || remember is not null)
            {
                line($"    return {output};");
            }
        }

        string Argument(Model.Member item)
        {
            var parameter = item.Parameter!;
            string value = Deferred(item) ? Placeholder(item) : Value(item);
            // A collection expression or null could select a different constructor without a parameter type.
            if (item.Target is not null || !Same(parameter.Type, item.Property.Type) || HasError(item.OnEntity!.Type))
            {
                line($"    {FullName(parameter.Type)} argument{parameter.Ordinal} = {value};");
                value = $"argument{parameter.Ordinal}";
            }

            return $"{Identifier(parameter.Name)}: {value}";
        }

        bool Deferred(Model.Member item) => cast.LeadsBack(item.Target?.GetCast(toModel));

        // A constructor may copy the list before the other end of the relationship exists.
        static string Placeholder(Model.Member item) => item.IsList ? "[]" : "null!";

        string Value(Model.Member member)
        {
            string value = $"{input}.{Identifier(member.Name)}";
            if (member.Target is not { } related)
            {
                var from = toModel ? member.OnEntity!.Type : member.Original!.Type;
                var to = toModel ? member.Original!.Type : member.OnEntity!.Type;
                return !Same(from, to) && CanBeNull(from) && CanBeNull(to) && !HasError(member.OnEntity!.Type)
                    ? Convert(value, FullName(to)) : value;
            }

            if (!member.IsList)
            {
                return Share(related) ? $"{related.EntityType}.{method}({value}, seen)" : Convert(value, ResultType(related));
            }

            var type = member.Property.Type;
            bool nullable = !toModel || AllowsNull(type) || !type.IsValueType && member.Property.NullableAnnotation == NullableAnnotation.None;
            string missing = $"{value} is null";
            if (!toModel && Unwrap(type).OriginalDefinition.ToDisplayString() == "System.Collections.Immutable.ImmutableArray<T>")
            {
                missing = $"{value} is not {{ IsDefault: false }}";
                if (!Same(type, Unwrap(type)))
                {
                    value += ".Value";
                }
            }

            string elements = Share(related)
                ? $"global::System.Linq.Enumerable.Select({value}, item => {related.EntityType}.{method}(item, seen))"
                : value;
            return $"{missing} ? {(nullable ? "null" : "[]")} : [.. {elements}]";
        }
    }
}
