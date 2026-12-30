using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

// Deviates from the repo RootNamespace rule per design decision: linked SDK source keeps the build task namespace.
namespace Assimalign.Cohesion.Build.Tasks.Internal;

internal sealed class ValueTypeGenerator
{
    private readonly TaskLoggingHelper _log;
    private readonly string _itemName;
    private readonly string _taskName;
    private readonly string[] _runtimeTypes;

    public ValueTypeGenerator(TaskLoggingHelper log, string itemName, string taskName, bool allowUlid)
    {
        _log = log;
        _itemName = itemName;
        _taskName = taskName;
        _runtimeTypes = Enum.GetNames(typeof(RuntimeType))
            .Where(name => allowUlid || name != nameof(RuntimeType.Ulid)).ToArray();
    }

    public ITaskItem[]? Generate(ITaskItem[] items, string outputPath)
    {
        try
        {
            string projectDirectory = DirectoryPrefix(".");
            string outputDirectory = DirectoryPrefix(outputPath);
            var contexts = new List<ValueTypeContext>();
            foreach (var item in items)
            {
                var context = ReadContext(item, projectDirectory, outputDirectory);
                if (context is not null)
                {
                    contexts.Add(context);
                }
            }

            // Validate every item before changing any generated output.
            if (_log.HasLoggedErrors)
            {
                return null;
            }

            var produced = new HashSet<string>(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var created = new List<ITaskItem>();
            foreach (var context in contexts)
            {
                var builder = new StringBuilder();
                GenerateValueType(builder, context);
                // Generated sources use CRLF on either MSBuild runtime and either checkout style.
                string content = builder.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
                if (!File.Exists(context.FilePath) || File.ReadAllText(context.FilePath) != content)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(context.FilePath)!);
                    File.WriteAllText(context.FilePath, content, new UTF8Encoding(false));
                    _log.LogMessage(MessageImportance.Normal, "Generated: {0}", context.FilePath);
                }

                produced.Add(context.FilePath);
                var generated = new TaskItem(context.Item);
                generated.SetMetadata("Name", context.Name);
                generated.SetMetadata("FilePath", context.FilePath);
                generated.SetMetadata("RelativePath", context.FilePath.Substring(outputDirectory.Length));
                created.Add(generated);
            }

            if (Directory.Exists(outputDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(outputDirectory, "*.generated.cs", SearchOption.AllDirectories))
                {
                    if (!produced.Contains(Path.GetFullPath(file)))
                    {
                        File.Delete(file);
                    }
                }
            }

            return created.ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log.LogErrorFromException(exception, showStackTrace: false);
            return null;
        }
    }

    // Include the separator so a sibling with the same directory prefix cannot match.
    private static string DirectoryPrefix(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private ValueTypeContext? ReadContext(ITaskItem item, string projectDirectory, string outputDirectory)
    {
        bool valid = true;
        var context = new ValueTypeContext { Item = item, Name = Path.GetFileNameWithoutExtension(item.ItemSpec) };
        valid &= ReadChoice(item, "RuntimeType", "COHVT001", null, out RuntimeType runtimeType, choices: _runtimeTypes);
        context.RuntimeType = runtimeType;
        context.Namespace = item.GetMetadata("Namespace");
        if (string.IsNullOrWhiteSpace(context.Namespace))
        {
            MetadataError(item, "Namespace", "COHVT002", "a nonempty C# namespace");
            valid = false;
        }

        valid &= ReadChoice(item, "Kind", "COHVT003", Kind.Struct, out Kind kind);
        context.IsClass = kind == Kind.Class;
        valid &= ReadChoice(item, "AccessModifier", "COHVT004", AccessModifier.None, out AccessModifier access,
            "Public, Internal, None (omitted or None emits no modifier)");
        // An omitted modifier preserves the accessibility supplied by another partial declaration.
        context.Access = access == AccessModifier.None ? "" : access.ToString().ToLowerInvariant() + " ";
        valid &= ReadBoolean(item, "HasImplicitOperators", out bool implicitOperators);
        context.HasImplicitOperators = implicitOperators;
        valid &= ReadBoolean(item, "HasIsValidMethod", out bool validation);
        context.HasValidation = validation;
        valid &= ReadBoolean(item, "HasCustomToString", out bool customToString);
        context.HasCustomToString = customToString;
        valid &= ReadChoice(item, "Comparison", "COHVT006", Comparison.Ordinal, out Comparison comparison);
        context.Comparison = comparison.ToString();
        if (!string.IsNullOrEmpty(item.GetMetadata("Comparison")) && runtimeType != RuntimeType.String)
        {
            MetadataError(item, "Comparison", "COHVT006", "Ordinal or OrdinalIgnoreCase, only with RuntimeType=String");
            valid = false;
        }

        context.FilePath = Path.GetFullPath(Path.Combine(outputDirectory,
            Path.GetDirectoryName(item.ItemSpec) ?? "", context.Name + ".generated.cs"));
        // An Include like ../ValueTypes/Id.cs can leave the project but re-enter the output directory.
        var pathComparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Path.IsPathRooted(item.ItemSpec) ||
            !context.FilePath.StartsWith(outputDirectory, pathComparison) ||
            !Path.GetFullPath(item.ItemSpec).StartsWith(projectDirectory, pathComparison))
        {
            _log.LogError(null, "COHVT007", null, null, 0, 0, 0, 0,
                "{0} '{1}' has an invalid Include. Use a relative path inside the project directory.", _itemName, item.ItemSpec);
            valid = false;
        }

        context.HasDeclaredValueConstructor = valid && DeclaresValueConstructor(item, context);
        return valid ? context : null;
    }

    private static readonly Regex _commentPattern = new Regex(@"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline);

    // A consumer partial may declare the value constructor itself (to normalize the value or narrow its
    // accessibility); generating a second one with the same signature would fail with CS0111.
    private static bool DeclaresValueConstructor(ITaskItem item, ValueTypeContext context)
    {
        string path = item.GetMetadata("FullPath");
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return false;
        }

        string source = _commentPattern.Replace(File.ReadAllText(path), " ");
        var constructor = new Regex(
            @"(?<![\w.]|\bnew\s+)" + Regex.Escape(context.Name) +
            @"\s*\(\s*(?:\[[^\]]*\]\s*)*(?<type>(?:global::)?[\w.]+)\??\s+@?\w+\s*\)\s*(?:\{|=>|:\s*(?:this|base)\b)");
        foreach (Match match in constructor.Matches(source))
        {
            if (IsRuntimeTypeName(match.Groups["type"].Value, context.RuntimeType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRuntimeTypeName(string name, RuntimeType runtimeType)
    {
        if (name.StartsWith("global::", StringComparison.Ordinal))
        {
            name = name.Substring("global::".Length);
        }
        if (name.StartsWith("System.", StringComparison.Ordinal))
        {
            name = name.Substring("System.".Length);
        }

        var (keyword, clrName) = runtimeType switch
        {
            RuntimeType.Int => ("int", "Int32"),
            RuntimeType.Short => ("short", "Int16"),
            RuntimeType.Long => ("long", "Int64"),
            RuntimeType.UInt => ("uint", "UInt32"),
            RuntimeType.UShort => ("ushort", "UInt16"),
            RuntimeType.ULong => ("ulong", "UInt64"),
            RuntimeType.Double => ("double", "Double"),
            RuntimeType.Decimal => ("decimal", "Decimal"),
            RuntimeType.String => ("string", "String"),
            RuntimeType.Guid => ("Guid", "Guid"),
            _ => ("Ulid", "Ulid")
        };
        return name == keyword || name == clrName;
    }

    private bool ReadChoice<T>(ITaskItem item, string metadata, string code, T? defaultValue, out T value,
        string? allowedValues = null, string[]? choices = null) where T : struct
    {
        string text = item.GetMetadata(metadata);
        if (text.Length == 0 && defaultValue.HasValue)
        {
            value = defaultValue.Value;
            return true;
        }

        choices ??= Enum.GetNames(typeof(T));
        if (choices.Contains(text, StringComparer.OrdinalIgnoreCase) && Enum.TryParse(text, true, out value))
        {
            return true;
        }

        value = default;
        MetadataError(item, metadata, code, allowedValues ?? string.Join(", ", choices));
        return false;
    }

    private bool ReadBoolean(ITaskItem item, string metadata, out bool value)
    {
        string text = item.GetMetadata(metadata);
        value = false;
        if (text.Length == 0 || bool.TryParse(text, out value))
        {
            return true;
        }

        MetadataError(item, metadata, "COHVT005", "true, false (default: false)");
        return false;
    }

    private void MetadataError(ITaskItem item, string metadata, string code, string allowed)
    {
        _log.LogError(null, code, null, null, 0, 0, 0, 0,
            "{0} '{1}' has invalid or missing {2} '{3}'. Allowed values: {4}.",
            _itemName, item.ItemSpec, metadata, item.GetMetadata(metadata), allowed);
    }

    private sealed class ValueTypeContext
    {
        public ITaskItem Item { get; set; } = null!;
        public string Name { get; set; } = "";
        public string Namespace { get; set; } = "";
        public string FilePath { get; set; } = "";
        public string Access { get; set; } = "";
        public string Comparison { get; set; } = "Ordinal";
        public RuntimeType RuntimeType { get; set; }
        public bool IsClass { get; set; }
        public bool HasValidation { get; set; }
        public bool HasImplicitOperators { get; set; }
        public bool HasCustomToString { get; set; }
        public bool HasDeclaredValueConstructor { get; set; }
        public bool IsString => RuntimeType == RuntimeType.String;
        // Double parsing saturates to infinity instead of throwing; identifiers have no numeric range.
        public bool CanOverflow => !IsString && RuntimeType != RuntimeType.Double && RuntimeType != RuntimeType.Guid && RuntimeType != RuntimeType.Ulid;
        public string NullableName => Name + (IsClass ? "?" : "");
        public string Type => RuntimeType == RuntimeType.Guid || RuntimeType == RuntimeType.Ulid
            ? "global::System." + RuntimeType
            : RuntimeType.ToString().ToLowerInvariant();
        public string Construct(string value) => "new " + Name + "(" + value + (HasValidation ? ", true)" : ")");
    }

    private enum RuntimeType { Int, Short, Long, UInt, UShort, ULong, Double, Decimal, String, Guid, Ulid }
    private enum Kind { Struct, Class }
    private enum AccessModifier { None, Public, Internal }
    private enum Comparison { Ordinal, OrdinalIgnoreCase }

    private void GenerateValueType(StringBuilder builder, ValueTypeContext context)
    {
        builder.AppendLine("// <auto-generated/>");
        builder.AppendLine($"// Generator: {_taskName}; {_itemName}: {context.Item.ItemSpec}");
        builder.AppendLine("#nullable enable");
        builder.AppendLine("using System;");
        builder.AppendLine();
        builder.AppendLine("namespace " + context.Namespace + ";");
        builder.AppendLine();
        builder.AppendLine("/// <summary>Represents a strongly typed " + context.Type + " value.</summary>");
        builder.AppendLine("[global::System.Text.Json.Serialization.JsonConverter(typeof(" + context.Name + "JsonConverter))]");
        if (!context.HasCustomToString)
        {
            builder.AppendLine("[global::System.Diagnostics.DebuggerDisplay(\"{Value}\")]");
        }
        builder.AppendLine(context.Access + (context.IsClass ? "sealed partial class " : "readonly partial struct ") + context.Name + " :");
        builder.AppendTabbedLine(1, $$"""
            global::System.Numerics.IEqualityOperators<{{context.Name}}, {{context.Name}}, bool>,
            global::System.Numerics.IComparisonOperators<{{context.Name}}, {{context.Name}}, bool>,
            global::System.IComparable<{{context.Name}}>,
            global::System.IEquatable<{{context.Name}}>{{(context.IsString ? "" : ",")}}
            """);
        if (!context.IsString)
        {
            builder.AppendTabbedLine(1, $"global::System.ISpanParsable<{context.Name}>,\nglobal::System.ISpanFormattable");
        }
        builder.AppendLine("{");
        GenerateConstruction(builder, context);
        GenerateEquality(builder, context);
        GenerateOperators(builder, context);
        if (!context.IsString)
        {
            GenerateParsing(builder, context);
        }
        GenerateWellKnownValues(builder, context);
        GenerateJsonConverter(builder, context);
        builder.AppendLine("}");
    }

    private static void GenerateConstruction(StringBuilder builder, ValueTypeContext context)
    {
        // The consumer partial owns the value constructor when it declares one.
        if (!context.HasDeclaredValueConstructor)
        {
            GenerateValueConstructor(builder, context);
        }
        builder.AppendTabbedLine(1, $$"""
            /// <summary>Gets the underlying runtime value. A default string struct has a null value.</summary>
            public {{context.Type}} Value { get; }
            """);
        if (!context.HasValidation)
        {
            return;
        }
        builder.AppendTabbedLine(1, $$"""

            private {{context.Name}}({{context.Type}} value, bool validated)
            {
                Value = value;
            }

            /// <summary>Determines whether a candidate runtime value satisfies this type's rules.</summary>
            /// <param name="value">The candidate value.</param>
            /// <param name="message">The failure reason, or null on success.</param>
            /// <returns>True when the value satisfies the rules; otherwise false.</returns>
            public static partial bool IsValid({{context.Type}} value, [global::System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? message);

            /// <summary>Creates a value object when the candidate satisfies its validation rules.</summary>
            /// <param name="value">The candidate runtime value.</param>
            /// <param name="result">The created value on success; otherwise default.</param>
            /// <returns>True when the value is valid; otherwise false.</returns>
            public static bool TryCreate({{context.Type}}{{(context.IsString ? "?" : "")}} value, {{(context.IsClass ? "[global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] " : "")}}out {{context.NullableName}} result)
            {
                result = default;
                if ({{(context.IsString ? "value is null || " : "")}}!IsValid(value, out _))
                {
                    return false;
                }

                result = {{context.Construct("value")}};
                return true;
            }
            """);
    }

    private static void GenerateValueConstructor(StringBuilder builder, ValueTypeContext context)
    {
        builder.AppendTabbedLine(1, $$"""
            /// <summary>Initializes a value object from its runtime value.</summary>
            /// <param name="value">The runtime value.</param>
            """);
        if (context.IsString && context.IsClass)
        {
            builder.AppendTabbedLine(1, "/// <exception cref=\"ArgumentNullException\">The value is null.</exception>");
        }
        if (context.HasValidation)
        {
            builder.AppendTabbedLine(1, "/// <exception cref=\"ArgumentException\">The value fails validation.</exception>");
        }
        builder.AppendTabbedLine(1, $"public {context.Name}({context.Type} value)\n{{");
        if (context.IsString && context.IsClass)
        {
            builder.AppendTabbedLine(2, "ArgumentNullException.ThrowIfNull(value);");
        }
        if (context.HasValidation)
        {
            builder.AppendTabbedLine(2, "if (!IsValid(value, out string? message))\n{\n\tthrow new ArgumentException(message, nameof(value));\n}");
        }
        builder.AppendTabbedLine(2, "Value = value;");
        builder.AppendTabbedLine(1, "}\n");
    }

    private static void GenerateEquality(StringBuilder builder, ValueTypeContext context)
    {
        string equality = context.IsString ? $"string.Equals(Value, other.Value, StringComparison.{context.Comparison})" : "Value.Equals(other.Value)";
        string comparison = context.IsString ? $"string.Compare(Value, other.Value, StringComparison.{context.Comparison})" : "Value.CompareTo(other.Value)";
        string hash = context.IsString ? $"Value is null ? 0 : StringComparer.{context.Comparison}.GetHashCode(Value)" : "Value.GetHashCode()";
        string display = context.IsString ? "Value ?? string.Empty" : context.RuntimeType == RuntimeType.Guid || context.RuntimeType == RuntimeType.Ulid ? "Value.ToString()" : "Value.ToString(global::System.Globalization.CultureInfo.InvariantCulture)";
        builder.AppendTabbedLine(1, $$"""

            /// <inheritdoc/>
            public bool Equals({{context.NullableName}} other) => {{(context.IsClass ? "other is not null && " : "")}}{{equality}};

            /// <inheritdoc/>
            public int CompareTo({{context.NullableName}} other) => {{(context.IsClass ? "other is null ? 1 : " : "")}}{{comparison}};

            /// <inheritdoc/>
            public override bool Equals(object? obj) => obj is {{context.Name}} other && Equals(other);

            /// <inheritdoc/>
            public override int GetHashCode() => {{hash}};
            """);
        if (!context.HasCustomToString)
        {
            builder.AppendTabbedLine(1, $$"""

                /// <summary>Returns the value's text, or an empty string for a default string value.</summary>
                /// <returns>The non-null textual representation.</returns>
                public override string ToString() => {{display}};
                """);
        }
    }

    private static void GenerateOperators(StringBuilder builder, ValueTypeContext context)
    {
        if (context.IsClass)
        {
            builder.AppendTabbedLine(1, $"\nprivate static int Compare({context.Name}? a, {context.Name}? b) => a is null ? (b is null ? 0 : -1) : a.CompareTo(b);");
        }
        // Explicit docs, not <inheritdoc/>: the operator interfaces name these parameters left and right.
        string operand = context.IsClass ? ", or null" : "";
        foreach (var (op, summary, relation) in new[]
        {
            ("==", "Determines whether two values are equal.", "equals"),
            ("!=", "Determines whether two values are not equal.", "does not equal"),
            (">", "Determines whether the first value is greater than the second.", "is greater than"),
            ("<", "Determines whether the first value is less than the second.", "is less than"),
            (">=", "Determines whether the first value is greater than or equal to the second.", "is greater than or equal to"),
            ("<=", "Determines whether the first value is less than or equal to the second.", "is less than or equal to")
        })
        {
            string equality = context.IsClass ? "(ReferenceEquals(a, b) || (a is not null && a.Equals(b)))" : "a.Equals(b)";
            string body = op == "==" ? equality : op == "!=" ? "!" + equality : (context.IsClass ? "Compare(a, b)" : "a.CompareTo(b)") + " " + op + " 0";
            string nulls = !context.IsClass ? "" : op is "==" or "!=" ? " Two nulls are equal; null never equals an instance." : " Null is less than every instance.";
            builder.AppendTabbedLine(1, $$"""

                /// <summary>{{summary}}{{nulls}}</summary>
                /// <param name="a">The first value to compare{{operand}}.</param>
                /// <param name="b">The second value to compare{{operand}}.</param>
                /// <returns>True when <paramref name="a"/> {{relation}} <paramref name="b"/>; otherwise false.</returns>
                public static bool operator {{op}}({{context.NullableName}} a, {{context.NullableName}} b) => {{body}};
                """);
        }
        if (!context.HasImplicitOperators)
        {
            return;
        }
        bool nullableString = context.IsClass && context.IsString;
        builder.AppendTabbedLine(1, $$"""

            /// <summary>Converts a value object to its runtime value.</summary>
            /// <param name="item">The value object.</param>
            /// <returns>The underlying runtime value{{(nullableString ? ", or null for a null object" : "")}}.</returns>
            """);
        if (context.IsClass && !context.IsString)
        {
            builder.AppendTabbedLine(1, "/// <exception cref=\"ArgumentNullException\">The object is null.</exception>");
        }
        if (nullableString)
        {
            builder.AppendTabbedLine(1, "[return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(item))]");
        }
        string toValue = nullableString ? "item?.Value" : context.IsClass ? "(item ?? throw new ArgumentNullException(nameof(item))).Value" : "item.Value";
        builder.AppendTabbedLine(1, $"public static implicit operator {context.Type}{(nullableString ? "?" : "")}({context.NullableName} item) => {toValue};");
        builder.AppendTabbedLine(1, $$"""

            /// <summary>Converts a runtime value to its value object.</summary>
            /// <param name="item">The runtime value.</param>
            /// <returns>The value object{{(nullableString ? ", or null for a null string" : "")}}.</returns>
            """);
        if (context.HasValidation)
        {
            builder.AppendTabbedLine(1, "/// <exception cref=\"ArgumentException\">The value fails validation.</exception>");
        }
        if (nullableString)
        {
            builder.AppendTabbedLine(1, "[return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(item))]");
        }
        builder.AppendTabbedLine(1, $"public static implicit operator {context.Name}{(nullableString ? "?" : "")}({context.Type}{(nullableString ? "?" : "")} item) => {(nullableString ? "item is null ? null : " : "")}new {context.Name}(item);");
    }

    private static void GenerateParsing(StringBuilder builder, ValueTypeContext context)
    {
        string syntax = context.RuntimeType == RuntimeType.Ulid ? "" : "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute." + (context.RuntimeType == RuntimeType.Guid ? "GuidFormat" : "NumericFormat") + ")] ";
        // Ulid formatting ignores the format; Guid and numeric formatting reject one they do not know.
        string formatException = context.RuntimeType == RuntimeType.Ulid ? "" : "\n/// <exception cref=\"FormatException\"><paramref name=\"format\"/> is not a format the runtime type supports.</exception>";
        builder.AppendTabbedLine(1, $$"""

            /// <inheritdoc/>{{formatException}}
            public string ToString({{syntax}}string? format, IFormatProvider? formatProvider) => Value.ToString(format, formatProvider);

            /// <inheritdoc/>{{formatException}}
            public bool TryFormat(Span<char> destination, out int charsWritten, {{syntax}}ReadOnlySpan<char> format, IFormatProvider? provider) => Value.TryFormat(destination, out charsWritten, format{{(context.RuntimeType == RuntimeType.Guid ? "" : ", provider")}});
            """);
        foreach (bool span in new[] { false, true })
        {
            string inputType = span ? "ReadOnlySpan<char>" : "string";
            string parameter = span ? "span" : "value";
            // Explicit docs, not <inheritdoc/>: IParsable<T> and ISpanParsable<T> name the text parameter s.
            string exceptions = DocLines(
                "/// <exception cref=\"FormatException\">The text cannot be parsed" + (context.HasValidation ? " or its value fails validation" : "") + ".</exception>",
                context.CanOverflow ? "/// <exception cref=\"OverflowException\">The parsed number is outside the runtime type's range.</exception>" : null,
                span ? null : "/// <exception cref=\"ArgumentNullException\">The text is null.</exception>");
            builder.AppendTabbedLine(1, $$"""

                /// <summary>Parses a runtime value using the current culture and validates it.</summary>
                /// <param name="{{parameter}}">The text to parse.</param>
                /// <returns>The parsed value object.</returns>
                {{exceptions}}
                public static {{context.Name}} Parse({{inputType}} {{parameter}}) => Parse({{parameter}}, null);

                /// <summary>Parses a runtime value using a format provider and validates it.</summary>
                /// <param name="{{parameter}}">The text to parse.</param>
                /// <param name="provider">An object that supplies culture-specific formatting information, or null for the current culture.</param>
                /// <returns>The parsed value object.</returns>
                {{exceptions}}
                public static {{context.Name}} Parse({{inputType}} {{parameter}}, IFormatProvider? provider)
                {
                """);
            if (!span)
            {
                builder.AppendTabbedLine(2, $"ArgumentNullException.ThrowIfNull({parameter});");
            }
            if (context.RuntimeType == RuntimeType.Ulid)
            {
                builder.AppendTabbedLine(2, $$"""
                    if (!{{context.Type}}.TryParse({{parameter}}, provider, out var parsed))
                    {
                        throw new FormatException();
                    }
                    """);
            }
            else
            {
                builder.AppendTabbedLine(2, $"var parsed = {context.Type}.Parse({parameter}, provider);");
            }
            if (context.HasValidation)
            {
                builder.AppendTabbedLine(2, "if (!IsValid(parsed, out string? message))\n{\n\tthrow new FormatException(message);\n}");
            }
            builder.AppendTabbedLine(2, $"return {context.Construct("parsed")};");
            builder.AppendTabbedLine(1, "}");
            string tryType = span ? "ReadOnlySpan<char>" : "[global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string?";
            string resultType = "[global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out " + context.Name;
            builder.AppendTabbedLine(1, $$"""

                /// <summary>Attempts to parse and validate a runtime value using the current culture.</summary>
                /// <param name="{{parameter}}">The text to parse.</param>
                /// <param name="result">The parsed value on success; otherwise default.</param>
                /// <returns>True when parsing and validation succeed; otherwise false.</returns>
                public static bool TryParse({{tryType}} {{parameter}}, {{resultType}} result) => TryParse({{parameter}}, null, out result);

                /// <summary>Attempts to parse and validate a runtime value using a format provider.</summary>
                /// <param name="{{parameter}}">The text to parse.</param>
                /// <param name="provider">An object that supplies culture-specific formatting information, or null for the current culture.</param>
                /// <param name="result">The parsed value on success; otherwise default.</param>
                /// <returns>True when parsing and validation succeed; otherwise false.</returns>
                public static bool TryParse({{tryType}} {{parameter}}, IFormatProvider? provider, {{resultType}} result)
                {
                    result = default;
                    if (!{{context.Type}}.TryParse({{parameter}}, provider, out var parsed){{(context.HasValidation ? " || !IsValid(parsed, out _)" : "")}})
                    {
                        return false;
                    }

                    result = {{context.Construct("parsed")}};
                    return true;
                }
                """);
        }
    }

    private static void GenerateWellKnownValues(StringBuilder builder, ValueTypeContext context)
    {
        if (context.RuntimeType != RuntimeType.Guid && context.RuntimeType != RuntimeType.Ulid)
        {
            return;
        }
        string newException = context.HasValidation ? "\n/// <exception cref=\"ArgumentException\">The generated identifier fails validation.</exception>" : "";
        string emptyException = context.HasValidation ? "\n/// <exception cref=\"ArgumentException\">The empty identifier fails validation.</exception>" : "";
        builder.AppendTabbedLine(1, $$"""

            /// <summary>Creates a new identifier.</summary>
            /// <returns>A newly generated identifier.</returns>{{newException}}
            public static {{context.Name}} New() => new {{context.Name}}({{context.Type}}.{{(context.RuntimeType == RuntimeType.Guid ? "NewGuid" : "NewUlid")}}());

            /// <summary>The identifier whose underlying value is empty.</summary>{{emptyException}}
            public static readonly {{context.Name}} Empty = new {{context.Name}}({{context.Type}}.Empty);
            """);
    }

    private static void GenerateJsonConverter(StringBuilder builder, ValueTypeContext context)
    {
        string getter = context.RuntimeType switch
        {
            RuntimeType.Int => "GetInt32()", RuntimeType.Short => "GetInt16()",
            RuntimeType.Long => "GetInt64()", RuntimeType.UInt => "GetUInt32()",
            RuntimeType.UShort => "GetUInt16()", RuntimeType.ULong => "GetUInt64()",
            RuntimeType.Double => "GetDouble()", RuntimeType.Decimal => "GetDecimal()",
            RuntimeType.Guid => "GetGuid()", _ => "GetString()!"
        };
        string write = context.IsString || context.RuntimeType == RuntimeType.Guid ? "WriteStringValue(value.Value)" : context.RuntimeType == RuntimeType.Ulid ? "WriteStringValue(value.Value.ToString())" : "WriteNumberValue(value.Value)";
        // Utf8JsonWriter failures the write methods propagate: oversized strings, non-finite doubles and writer state.
        string writeExceptions = DocLines(
            context.IsString ? "/// <exception cref=\"ArgumentException\">The underlying string is too long for the writer to encode.</exception>" : null,
            context.RuntimeType == RuntimeType.Double ? "/// <exception cref=\"ArgumentException\">The underlying value is NaN or infinite, which a JSON number cannot represent.</exception>" : null,
            "/// <exception cref=\"InvalidOperationException\">Validation is enabled, and writing a value at the writer's current position would produce invalid JSON.</exception>");
        string propertyNameExceptions = DocLines(
            context.IsString ? "/// <exception cref=\"global::System.Text.Json.JsonException\">The underlying string is null.</exception>" : null,
            context.IsString ? "/// <exception cref=\"ArgumentException\">The underlying string is too long for a JSON property name.</exception>" : null,
            "/// <exception cref=\"InvalidOperationException\">Validation is enabled, and writing a property name at the writer's current position would produce invalid JSON.</exception>");
        builder.AppendTabbedLine(1, $$"""

            /// <summary>Converts <see cref="{{context.Name}}"/> values and dictionary keys to and from JSON.</summary>
            /// <remarks>Public so source-generated serializer contexts in other assemblies can construct it.</remarks>
            public sealed partial class {{context.Name}}JsonConverter : global::System.Text.Json.Serialization.JsonConverter<{{context.Name}}>
            {
                // Deviates from the private-constructor rule: System.Text.Json requires a public parameterless constructor.
                /// <summary>Initializes the converter for use by System.Text.Json serializer contexts.</summary>
                public {{context.Name}}JsonConverter()
                {
                }

                /// <summary>Reads a value from its JSON representation.</summary>
                /// <param name="reader">The reader positioned at the value.</param>
                /// <param name="typeToConvert">The type being converted.</param>
                /// <param name="options">The serializer options.</param>
                /// <returns>The converted value{{(context.IsClass ? "" : ", or default for JSON null")}}.</returns>
                /// <exception cref="global::System.Text.Json.JsonException">The JSON value cannot be parsed or fails validation.</exception>
                public override {{context.Name}} Read(ref global::System.Text.Json.Utf8JsonReader reader, Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options)
                {
            """);
        if (!context.IsClass)
        {
            builder.AppendTabbedLine(3, "if (reader.TokenType == global::System.Text.Json.JsonTokenType.Null)\n{\n\treturn default;\n}\n");
        }
        builder.AppendTabbedLine(3, "try\n{");
        if (context.RuntimeType == RuntimeType.Ulid)
        {
            builder.AppendTabbedLine(4, "var value = ParseUlid(reader.GetString());");
        }
        else
        {
            builder.AppendTabbedLine(4, "var value = reader." + getter + ";");
        }
        AppendJsonConstruction(builder, context, 4);
        AppendJsonCatch(builder, 3);
        builder.AppendTabbedLine(2, $$"""
                }

                /// <summary>Writes the underlying runtime value as JSON.</summary>
                /// <param name="writer">The writer receiving the value.</param>
                /// <param name="value">The value to write.</param>
                /// <param name="options">The serializer options.</param>
                {{writeExceptions}}
                public override void Write(global::System.Text.Json.Utf8JsonWriter writer, {{context.Name}} value, global::System.Text.Json.JsonSerializerOptions options) => writer.{{write}};

                /// <summary>Reads a dictionary key from a JSON property name.</summary>
                /// <param name="reader">The reader positioned at the property name.</param>
                /// <param name="typeToConvert">The type being converted.</param>
                /// <param name="options">The serializer options.</param>
                /// <returns>The converted dictionary key.</returns>
                /// <exception cref="global::System.Text.Json.JsonException">The property name cannot be parsed or fails validation.</exception>
                public override {{context.Name}} ReadAsPropertyName(ref global::System.Text.Json.Utf8JsonReader reader, Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options)
                {
                    try
                    {
                """);
        if (context.IsString)
        {
            builder.AppendTabbedLine(4, "var value = reader.GetString()!;");
            AppendJsonConstruction(builder, context, 4);
        }
        else if (context.RuntimeType == RuntimeType.Ulid)
        {
            builder.AppendTabbedLine(4, "var value = ParseUlid(reader.GetString());");
            AppendJsonConstruction(builder, context, 4);
        }
        else
        {
            builder.AppendTabbedLine(4, "return Parse(reader.GetString()!, global::System.Globalization.CultureInfo.InvariantCulture);");
        }
        AppendJsonCatch(builder, 3);
        builder.AppendTabbedLine(2, $$"""
                }

                /// <summary>Writes a dictionary key as a JSON property name.</summary>
                /// <param name="writer">The writer receiving the property name.</param>
                /// <param name="value">The dictionary key to write.</param>
                /// <param name="options">The serializer options.</param>
                {{propertyNameExceptions}}
                public override void WriteAsPropertyName(global::System.Text.Json.Utf8JsonWriter writer, {{context.Name}} value, global::System.Text.Json.JsonSerializerOptions options)
                {
                """);
        if (context.IsString)
        {
            builder.AppendTabbedLine(3, "if (value.Value is null)\n{\n\tthrow new global::System.Text.Json.JsonException(new ArgumentNullException(nameof(value.Value)).Message);\n}\nwriter.WritePropertyName(value.Value);");
        }
        else
        {
            builder.AppendTabbedLine(3, "writer.WritePropertyName(value.Value.ToString(null, global::System.Globalization.CultureInfo.InvariantCulture));");
        }
        builder.AppendTabbedLine(2, "}");
        if (context.RuntimeType == RuntimeType.Ulid)
        {
            builder.AppendTabbedLine(2, """

                /// <summary>Parses the underlying ULID from JSON text.</summary>
                /// <param name="text">The text to parse.</param>
                /// <returns>The parsed ULID.</returns>
                /// <exception cref="FormatException">The text is not a valid ULID.</exception>
                private static global::System.Ulid ParseUlid(string? text)
                {
                    if (!global::System.Ulid.TryParse(text, out var value))
                    {
                        throw new FormatException();
                    }

                    return value;
                }
                """);
        }
        builder.AppendTabbedLine(1, "}");
    }

    private static void AppendJsonConstruction(StringBuilder builder, ValueTypeContext context, ushort tabs)
    {
        if (context.HasValidation)
        {
            builder.AppendTabbedLine(tabs, "if (!IsValid(value, out string? message))\n{\n\tthrow new global::System.Text.Json.JsonException(message);\n}");
        }
        builder.AppendTabbedLine(tabs, "return " + context.Construct("value") + ";");
    }

    private static void AppendJsonCatch(StringBuilder builder, ushort tabs)
    {
        builder.AppendTabbedLine(tabs, "}\ncatch (Exception exception) when (exception is FormatException || exception is ArgumentException || exception is OverflowException || exception is InvalidOperationException)\n{\n\tthrow new global::System.Text.Json.JsonException(exception.Message, exception);\n}");
    }

    // Joins the documentation lines that apply, so an omitted line leaves no blank line before the member.
    private static string DocLines(params string?[] lines) => string.Join("\n", lines.Where(line => line is not null));
}
