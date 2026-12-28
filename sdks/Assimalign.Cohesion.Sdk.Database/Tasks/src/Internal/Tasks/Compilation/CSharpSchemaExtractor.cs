using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Sql.Schema;

namespace Assimalign.Cohesion.Sdk.Database.Tasks.Internal;

/// <summary>
/// Reads the deliberately small, analyzable Database schema DSL from consumer C#: one schema
/// declaration per database. It never emits or invokes the consumer assembly.
/// </summary>
internal sealed class CSharpSchemaExtractor
{
    private const string schemaType = "Assimalign.Cohesion.Database.Sql.Schema.SqlSchema";
    private const string engineAssembly = "Assimalign.Cohesion.Database.Sql";
    private const string migrationsAssembly = engineAssembly + ".Schema.Migrations";
    private const string schemaExtensionsType = migrationsAssembly + ".SqlSchemaExtensions";
    private const string databaseBuilderType = engineAssembly + ".SqlDatabaseBuilder";
    private const string engineBuilderType = engineAssembly + ".SqlDatabaseEngineBuilder";

    private static readonly SymbolDisplayFormat _typeDisplayFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions:
            SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    private readonly Action<SchemaSourceDiagnostic> _report;
    private bool _hasErrors;

    /// <summary>
    /// Initializes a new instance of the <see cref="CSharpSchemaExtractor"/> class.
    /// </summary>
    /// <param name="report">The callback that receives each schema source diagnostic.</param>
    /// <exception cref="ArgumentNullException"><paramref name="report"/> is <see langword="null"/>.</exception>
    public CSharpSchemaExtractor(Action<SchemaSourceDiagnostic> report)
    {
        _report = report ?? throw new ArgumentNullException(nameof(report));
    }

    /// <summary>
    /// Extracts every database's schema declaration from the consumer sources.
    /// </summary>
    /// <param name="sourcePaths">The consumer C# source files.</param>
    /// <param name="referencePaths">The compiler reference assemblies.</param>
    /// <param name="assemblyName">The consumer assembly's simple name.</param>
    /// <param name="languageVersion">The consumer's C# language version.</param>
    /// <param name="defineConstants">The consumer's preprocessor constants.</param>
    /// <returns>One model per declared database in ordinal name order, or null after a reported error.</returns>
    public IReadOnlyList<SchemaSourceModel>? Extract(
        IReadOnlyList<string> sourcePaths,
        IReadOnlyList<string> referencePaths,
        string assemblyName,
        string? languageVersion,
        string? defineConstants)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        ArgumentNullException.ThrowIfNull(referencePaths);

        CSharpParseOptions parseOptions = CreateParseOptions(languageVersion, defineConstants);
        var syntaxTrees = new List<SyntaxTree>();
        foreach (string sourcePath in sourcePaths
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static path => path, StringComparer.Ordinal))
        {
            try
            {
                syntaxTrees.Add(CSharpSyntaxTree.ParseText(
                    File.ReadAllText(sourcePath),
                    parseOptions,
                    sourcePath));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Error("COHDBSDK100", $"Could not read C# schema source '{sourcePath}': {exception.Message}", location: null, sourcePath);
            }
        }

        var references = new List<MetadataReference>();
        foreach (string referencePath in referencePaths
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static path => path, StringComparer.Ordinal))
        {
            try
            {
                references.Add(MetadataReference.CreateFromFile(referencePath));
            }
            catch (Exception exception) when (exception is BadImageFormatException or IOException)
            {
                Error("COHDBSDK100", $"Could not read compiler reference '{referencePath}': {exception.Message}", location: null, referencePath);
            }
        }

        if (_hasErrors)
        {
            return null;
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees,
            references,
            new CSharpCompilationOptions(
                OutputKind.ConsoleApplication,
                deterministic: true,
                nullableContextOptions: NullableContextOptions.Enable));

        var schemas = new List<SchemaSourceModel>();
        var declaredAt = new Dictionary<string, Location>(StringComparer.OrdinalIgnoreCase);
        foreach (var tree in syntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
            var calls = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
            var registrations = new HashSet<InvocationExpressionSyntax>();
            foreach (var call in calls)
            {
                if (ResolveMethod(model, call) is not { } method) { continue; }
                if (method.Name is "Script" or "Scripts" && IsEngineType(method.ContainingType, databaseBuilderType))
                {
                    Error("COHDBSDK110", "Declared scripts are runtime journaled migrations. Provision them with an Apply-mode deployment before Verify-mode startup outside SDK schema compilation.", call.GetLocation());
                }
                bool factory = IsSchemaFactory(method);
                if (!factory && !IsAddDatabase(method)) { continue; }
                var callback = UnwrapLambda(GetArgument(call, method, "configure", 1));
                if (callback is null)
                {
                    if (factory) { Error("COHDBSDK103", "The schema configuration must be an inline lambda.", call.GetLocation()); }
                    continue;
                }

                var nameExpression = GetArgument(call, method, "name", 0);
                string? name = nameExpression is null ? null : ConstantString(model, nameExpression);
                // Only replay calls that bind to the declaration API. The database name is
                // checked once the callback is known to contain a declaration.
                var locations = new Dictionary<string, Location>(StringComparer.OrdinalIgnoreCase);
                var builder = SqlDatabaseSchemaBuilder.Create(name is not null && DatabaseFileNames.GetRefusalMessage(name) is null ? name : "invalid");
                bool declared = ReadCallback(callback, builder, "", model, locations, registrations);
                if (!factory && !declared) { continue; }
                if (name is null)
                {
                    Error("COHDBSDK102", "The database name must be a compile-time string constant on SqlSchema.Create, SqlSchema.Compile or AddDatabase.", call.GetLocation());
                    continue;
                }
                if (!ValidateDatabaseName(name, call.GetLocation(), declaredAt)) { continue; }
                schemas.Add(new SchemaSourceModel(name, builder.Build(), locations, call.GetLocation()));
            }
            foreach (var call in calls)
            {
                if (!registrations.Contains(call) && ResolveMethod(model, call) is { } method &&
                    IsSchemaRegistration(method) && method.Name != "AddDatabase" && !ConsumesSchema(method))
                {
                    Error("COHDBSDK102", "A schema declaration needs the callback parameter of AddDatabase with a constant database name.", CallLocation(call));
                }
            }
        }

        if (schemas.Count == 0 && !_hasErrors)
        {
            Error("COHDBSDK101", "Database schema compilation requires at least one schema declaration from SqlSchema.Create, SqlSchema.Compile or AddDatabase. The build found 0.", null);
        }
        return _hasErrors ? null : schemas.OrderBy(schema => schema.Name, StringComparer.Ordinal).ToArray();
    }

    private bool ValidateDatabaseName(string name, Location location, Dictionary<string, Location> declaredAt)
    {
        if (DatabaseFileNames.GetRefusalMessage(name) is { } refusal)
        {
            Error(
                "COHDBSDK102",
                $"Database name '{name}' cannot name its schema artifact '{name}.schema.json'. {refusal}",
                location);
            return false;
        }

        if (declaredAt.TryGetValue(name, out Location? first))
        {
            FileLinePositionSpan span = first.GetLineSpan();
            Error(
                "COHDBSDK101",
                $"Database '{name}' has more than one schema declaration; the first is at {span.Path}({span.StartLinePosition.Line + 1}). " +
                "Use SqlSchema.Create(name, configure), SqlSchema.Compile(name, configure), or " +
                "one AddDatabase callback. The SDK writes one artifact per database name, so a name is unique " +
                "across every engine of the project, and names compare ignoring case.",
                location);
            return false;
        }

        declaredAt.Add(name, location);
        return true;
    }

    // Start each chain at the bound parameter. Following syntax upwards (including
    // parentheses and static extension receivers) accounts for every use exactly once.
    private bool ReadCallback(LambdaExpressionSyntax callback, object builder, string prefix, SemanticModel model,
        Dictionary<string, Location> locations, HashSet<InvocationExpressionSyntax> registrations)
    {
        bool declared = false;
        bool complete = false;
        if (model.GetSymbolInfo(callback).Symbol is not IMethodSymbol { Parameters: [var parameter] })
        {
            Error("COHDBSDK103", "The build needs an inline callback with one builder parameter.", callback.GetLocation());
            return false;
        }
        bool engine = IsEngineType(parameter.Type, databaseBuilderType);
        foreach (var root in callback.Body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
        {
            if (root.Identifier.ValueText != parameter.Name ||
                !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(root).Symbol, parameter)) { continue; }
            var context = root.Ancestors().TakeWhile(node => node != callback).ToArray();
            string? restriction = context.Any(node => node is ForStatementSyntax or CommonForEachStatementSyntax
                or WhileStatementSyntax or DoStatementSyntax or QueryExpressionSyntax) ? "used inside a loop"
                : context.Any(node => node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
                    ? "captured in another function" : null;
            if (!engine && restriction is not null)
            {
                Unsupported(root, restriction);
                continue;
            }

            string path = prefix;
            object? receiver = builder;
            ExpressionSyntax expression = Outer(root);
            bool called = false;
            while (NextCall(expression, model) is { } next)
            {
                var (call, method) = next;
                bool extension = IsSchemaRegistration(method);
                // The database builder also configures principals, provisioning and scripts.
                // Only its own fluent methods preserve the database receiver.
                if (engine && receiver == builder && !extension)
                {
                    if (IsEngineType(method.ContainingType, databaseBuilderType) && IsEngineType(method.ReturnType, databaseBuilderType))
                    {
                        expression = Outer(call);
                        continue;
                    }
                    if ((method.IsExtensionMethod || method.ContainingType.IsExtension) && IsExternal(method, model))
                    {
                        Unsupported(call, "passed to other code");
                    }
                    break;
                }
                if (!extension && !IsBuilder(method.ContainingType))
                {
                    Unsupported(call, "passed to other code");
                    receiver = null;
                    break;
                }
                called = true;
                if (extension)
                {
                    registrations.Add(call);
                    if (restriction is not null)
                    {
                        Unsupported(CallLocation(call), restriction);
                        expression = Outer(call);
                        continue;
                    }
                    bool value = ConsumesSchema(method);
                    if (complete || value && declared)
                    {
                        Error("COHDBSDK105", "A complete schema cannot be combined with another declaration.", call.GetLocation());
                    }
                    complete |= value;
                    declared |= !value;
                    if (value) { expression = Outer(call); continue; }
                }
                try
                {
                    receiver = Apply(receiver!, ref path, call, method, model, locations, registrations);
                }
                catch (InvalidOperationException exception)
                {
                    Error("COHDBSDK105", exception.Message, CallLocation(call));
                    receiver = null;
                }
                expression = Outer(call);
                if (receiver is null) { break; }
            }
            if (receiver is null) { continue; }
            if (engine && receiver == builder)
            {
                // Registrations in a source helper or on a local are found by the second pass.
                if (expression.Parent is ArgumentSyntax { Parent.Parent: ExpressionSyntax target } &&
                    model.GetSymbolInfo(target).Symbol is IMethodSymbol method && IsExternal(method, model))
                {
                    Unsupported(expression, "passed to other code");
                }
                continue;
            }
            if (!called || expression.Parent is not (ExpressionStatementSyntax or LambdaExpressionSyntax))
            {
                Unsupported(expression, expression.Parent is ArgumentSyntax ? "passed to other code" : "stored or used outside a direct call");
            }
        }
        return declared;
    }

    private static bool IsExternal(IMethodSymbol method, SemanticModel model)
        => method.ContainingAssembly?.Name is not (engineAssembly or migrationsAssembly) &&
            !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, model.Compilation.Assembly);

    private void Unsupported(SyntaxNode node, string reason) => Unsupported(node.GetLocation(), reason);

    private void Unsupported(Location location, string reason)
        => Error("COHDBSDK108", $"The build cannot read a schema builder {reason}. Write direct calls on the inline callback parameter.", location);

    private static ExpressionSyntax Outer(ExpressionSyntax expression)
    {
        while (expression.Parent is ParenthesizedExpressionSyntax parent) { expression = parent; }
        return expression;
    }

    private static (InvocationExpressionSyntax Call, IMethodSymbol Method)? NextCall(ExpressionSyntax receiver, SemanticModel model)
    {
        if (receiver.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } member &&
            member.Expression == receiver && ResolveMethod(model, call) is { } method) { return (call, method); }
        if (receiver.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax outer } &&
            ResolveMethod(model, outer) is { IsStatic: true } extension && IsSchemaRegistration(extension) &&
            GetArgument(outer, extension, "builder", 0) == receiver) { return (outer, extension); }
        return null;
    }

    private static Location CallLocation(InvocationExpressionSyntax call) =>
        call.Expression is MemberAccessExpressionSyntax access ? access.Name.GetLocation() : call.GetLocation();

    private object? Apply(object receiver, ref string path, InvocationExpressionSyntax call, IMethodSymbol method,
        SemanticModel model, Dictionary<string, Location> locations, HashSet<InvocationExpressionSyntax> registrations)
    {
        var location = CallLocation(call);
        ExpressionSyntax? Argument(string name)
        {
            var parameter = method.Parameters.FirstOrDefault(item => item.Name == name);
            return parameter is null ? null : GetArgument(call, method, name, parameter.Ordinal);
        }
        string Text(string name)
        {
            if (Argument(name) is { } argument && ConstantString(model, argument) is { } text && !string.IsNullOrWhiteSpace(text))
            { return text; }
            Error(name == "name" ? "COHDBSDK102" : "COHDBSDK104",
                $"{method.Name} needs a non-empty compile-time string constant for '{name}'.", location);
            return string.Empty;
        }
        int Number(string name)
        {
            var parameter = method.Parameters.FirstOrDefault(item => item.Name == name);
            if (parameter is not null && GetArgument(call, method, name, parameter.Ordinal) is { } expression)
            {
                // Only accept constants C# can pass to this parameter. Converting an
                // arbitrary constant could parse a string, round a fraction or overflow.
                if (model.ClassifyConversion(expression, parameter.Type).IsImplicit &&
                    model.GetConstantValue(expression) is { HasValue: true, Value: { } value })
                {
                    return Convert.ToInt32(value, CultureInfo.InvariantCulture);
                }
            }
            else if (parameter is { HasExplicitDefaultValue: true, ExplicitDefaultValue: int fallback }) { return fallback; }
            Error("COHDBSDK104", $"{method.Name} needs a compile-time integer constant for '{name}'.", location);
            return 0;
        }
        string[] Columns(bool allowEmpty = false)
        {
            var list = new List<string>();
            var arguments = method.Parameters is [.., { IsParams: true }]
                ? call.ArgumentList.Arguments.Select(arg => arg.Expression)
                : Argument("columns") is { } columnsArgument ? new[] { columnsArgument } : [];
            if (!allowEmpty && !arguments.Any())
            {
                Error("COHDBSDK104", "Column names must be compile-time string constants.", location);
                return [];
            }
            foreach (var expression in arguments)
            {
                var values = Unwrap(expression) switch
                {
                    ArrayCreationExpressionSyntax { Initializer: { } init } => init.Expressions.ToArray(),
                    ImplicitArrayCreationExpressionSyntax array => array.Initializer.Expressions.ToArray(),
                    CollectionExpressionSyntax collection when collection.Elements.All(e => e is ExpressionElementSyntax) =>
                        collection.Elements.Cast<ExpressionElementSyntax>().Select(e => e.Expression).ToArray(),
                    _ => [expression],
                };
                foreach (var value in values)
                {
                    if (ConstantString(model, value) is { } text) { list.Add(text); }
                    else { Error("COHDBSDK104", "Column names must be compile-time string constants.", location); }
                }
            }
            return [.. list];
        }
        void Read(string parameter, object child, string childPath)
        {
            if (UnwrapLambda(Argument(parameter)) is { } lambda)
            {
                ReadCallback(lambda, child, childPath, model, locations, registrations);
            }
            else { Error("COHDBSDK103", $"{method.Name} requires an inline lambda.", location); }
        }

        switch (receiver)
        {
            case SqlDatabaseSchemaBuilder database when method.Name == "Schema":
                string schemaName = Argument("name") is null ? "dbo" : Text("name");
                string schemaPath = schemaName.Equals("dbo", StringComparison.OrdinalIgnoreCase) ? "" : $"schemas.{schemaName}.";
                locations[$"schemas.{schemaName}"] = location;
                database.Schema(schemaName, schema => Read(method.IsStatic || IsSchemaRegistration(method) ? "declare" : "configure", schema, schemaPath));
                return database;
            case SqlDatabaseSchemaBuilder database when method.Name == "Domain":
                string domainName = Text("name");
                path = $"types.{domainName}";
                locations[path] = location;
                return database.Domain(domainName);
            case SqlDatabaseSchemaBuilder database when method.Name == "AllowDestructiveChanges":
                database.AllowDestructiveChanges();
                return database;
            case SqlDomainBuilder domain:
                locations[path] = location;
                domain.DecimalType(Number("precision"), Number("scale"));
                return null;
            case SqlSchemaBuilder schema:
                string tableName = Text("name");
                string tablePath = $"{path}tables.{tableName}";
                locations[tablePath] = location;
                schema.Table(tableName, table => Read("configure", table, tablePath));
                return null;
            case SqlTableBuilder table:
                string name = Text("name");
                string category = method.Name switch { "Column" => "columns", "Index" => "indexes", _ => "constraints" };
                // Cross-kind clashes are reported against whichever catalog entry the
                // document validator visits last. Point either path at the second call.
                if (category != "columns")
                {
                    locations[$"{path}.constraints.{name}"] = location;
                    locations[$"{path}.indexes.{name}"] = location;
                }
                path = $"{path}.{category}.{name}";
                locations[path] = location;
                return method.Name switch
                {
                    "Column" => table.Column(name),
                    "Index" => table.Index(name),
                    _ => table.Constraint(name),
                };
            case SqlColumnBuilder column:
                if (method.Name == "Default")
                {
                    locations[path + ".defaultLiteral"] = location;
                    if (Argument("value") is not { } value || model.GetConstantValue(value) is not { HasValue: true } constant)
                    {
                        Error("COHDBSDK109", "Default needs a compile-time constant. Use DefaultSql for a SQL literal.", location);
                        return null;
                    }
                    object? literal = constant.Value;
                    if (model.GetTypeInfo(value).Type?.TypeKind == TypeKind.Enum)
                    { literal = Convert.ToDecimal(literal, CultureInfo.InvariantCulture); }
                    return column.Default(literal);
                }
                if (method.Name == "DefaultSql")
                {
                    locations[path + ".defaultLiteral"] = location;
                    return column.DefaultSql(Text("sqlLiteral"));
                }
                if (method.Name == "NotNull") { return column.NotNull(); }
                locations[path + ".type"] = location;
                return method.Name switch
                {
                    "BooleanType" => column.BooleanType(),
                    "TinyintType" => column.TinyintType(),
                    "SmallintType" => column.SmallintType(),
                    "IntType" => column.IntType(),
                    "BigintType" => column.BigintType(),
                    "RealType" => column.RealType(),
                    "DoubleType" => column.DoubleType(),
                    "DecimalType" when method.Parameters.Length > 0 => column.DecimalType(Number("precision"), Number("scale")),
                    "DecimalType" => column.DecimalType(),
                    "CharType" => column.CharType(Number("length")),
                    "VarcharType" => column.VarcharType(Number("length")),
                    "TextType" => column.TextType(),
                    "VarbinaryType" => column.VarbinaryType(Number("length")),
                    "BlobType" => column.BlobType(),
                    "DateType" => column.DateType(),
                    "TimeType" => column.TimeType(),
                    "TimestampType" => column.TimestampType(),
                    "TimestamptzType" => column.TimestamptzType(),
                    "IntervalType" => column.IntervalType(),
                    "UuidType" => column.UuidType(),
                    "JsonType" => column.JsonType(),
                    "JsonbType" => column.JsonbType(),
                    "CustomType" => column.CustomType(Text("name")),
                    _ => null,
                };
            case SqlConstraintBuilder constraint:
                string owner = path[..path.LastIndexOf(".constraints.", StringComparison.Ordinal)];
                locations[path + ".columns"] = location;
                switch (method.Name)
                {
                    case "Check":
                        locations[path + ".expression"] = location;
                        constraint.Check(Text("sql"));
                        break;
                    case "PrimaryKey":
                        locations[owner + ".primaryKey"] = location;
                        constraint.PrimaryKey(Columns());
                        break;
                    case "Unique":
                        locations[owner + ".indexes." + path[(owner.Length + ".constraints.".Length)..] + ".columns"] = location;
                        constraint.Unique(Columns());
                        break;
                    case "ForeignKey": return constraint.ForeignKey(Columns());
                }
                return null;
            case SqlIndexBuilder index:
                locations[path + ".method"] = location;
                locations[path + ".columns"] = location;
                string[] names = Columns();
                if (method.Name == "BTree") { return (index.BTree(names), names); }
                locations[path + ".fullTextConfiguration"] = location;
                if (method.Parameters.Length == 2) { index.FullText(Text("configuration"), names); }
                else { index.FullText(names); }
                return null;
            case (SqlBTreeIndexBuilder tree, string[] keys):
                switch (method.Name)
                {
                    case "Unique":
                        locations[path + ".isUnique"] = location;
                        tree.Unique();
                        break;
                    case "Where":
                        locations[path + ".predicate"] = location;
                        tree.Where(Text("sql"));
                        break;
                    case "Include":
                        locations[path + ".includedColumns"] = location;
                        tree.Include(Columns());
                        break;
                    case "Descending":
                    case "NullsFirst":
                    case "NullsLast":
                        // Keep a location for each key, including those selected by a parameterless call.
                        string[] selected = Columns(allowEmpty: true);
                        foreach (string keyName in selected.Length == 0 ? keys : selected)
                        {
                            locations[$"{path}.{method.Name}.{keyName}"] = location;
                        }
                        if (method.Name == "Descending") { tree.Descending(selected); }
                        else if (method.Name == "NullsFirst") { tree.NullsFirst(selected); }
                        else { tree.NullsLast(selected); }
                        break;
                }
                return receiver;
            case SqlForeignKeyBuilder key:
                locations[path + ".referencedSchema"] = location;
                locations[path + ".referencedObject"] = location;
                locations[path + ".referencedColumns"] = location;
                string parent = Text("table");
                var columns = method.Parameters is [.., { Name: "columns" }] ? Columns() : [Text("column")];
                return Argument("schema") is null ? key.References(parent, columns) : key.References(Text("schema"), parent, columns);
            case SqlReferenceBuilder reference:
                locations[path + (method.Name == "OnDelete" ? ".onDelete" : ".onUpdate")] = location;
                var action = (CompiledSchemaReferentialAction)Number("action");
                return method.Name == "OnDelete" ? reference.OnDelete(action) : reference.OnUpdate(action);
            default:
                Unsupported(call, "used outside its declaration");
                return null;
        }
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parent) { expression = parent.Expression; }
        return expression;
    }

    private static string? ConstantString(SemanticModel model, ExpressionSyntax expression)
    {
        Optional<object?> value = model.GetConstantValue(expression);
        return value.HasValue ? value.Value as string : null;
    }

    private static LambdaExpressionSyntax? UnwrapLambda(ExpressionSyntax? expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }
        return expression as LambdaExpressionSyntax;
    }

    private static ExpressionSyntax? GetArgument(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        string parameterName,
        int fallbackIndex)
    {
        foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
        {
            if (string.Equals(argument.NameColon?.Name.Identifier.ValueText, parameterName, StringComparison.Ordinal))
            {
                return argument.Expression;
            }
        }
        return fallbackIndex < invocation.ArgumentList.Arguments.Count && invocation.ArgumentList.Arguments[fallbackIndex].NameColon is null
            ? invocation.ArgumentList.Arguments[fallbackIndex].Expression
            : null;
    }

    private static IMethodSymbol? ResolveMethod(SemanticModel model, InvocationExpressionSyntax invocation)
    {
        SymbolInfo info = model.GetSymbolInfo(invocation);
        if (info.Symbol is IMethodSymbol method) { return method; }
        // A bad argument can also unbind its enclosing calls. Prefer the overload
        // that takes the supplied arguments over Compile() or DecimalType().
        int count = invocation.ArgumentList.Arguments.Count;
        var candidates = info.CandidateSymbols.OfType<IMethodSymbol>();
        return candidates.FirstOrDefault(candidate => candidate.Parameters.Length == count)
            ?? candidates.FirstOrDefault(candidate => candidate.Parameters.Length > count)
            ?? candidates.FirstOrDefault();
    }

    private static bool IsSchemaFactory(IMethodSymbol method) =>
        method.Name is "Create" or "Compile" && method.Parameters.Length == 2 &&
        method.ContainingAssembly.Name == engineAssembly + ".Schema" && DisplayTypeName(method.ContainingType) == schemaType;

    private static bool IsBuilder(ITypeSymbol type) =>
        type.ContainingAssembly?.Name == engineAssembly + ".Schema" && type.Name.EndsWith("Builder", StringComparison.Ordinal);

    private static bool ConsumesSchema(IMethodSymbol method) =>
        method.Parameters.Length > 0 && DisplayTypeName(method.Parameters[^1].Type) == schemaType;

    private static bool IsEngineType(ITypeSymbol type, string name)
        => type.ContainingAssembly?.Name == engineAssembly && DisplayTypeName(type) == name;

    internal static bool IsSchemaRegistration(IMethodSymbol method)
    {
        if (method.Name is not ("Schema" or "AddDatabase" or "Domain" or "AllowDestructiveChanges")) { return false; }
        string builder = method.Name == "AddDatabase" ? engineBuilderType : databaseBuilderType;
        if (method.ContainingType is { IsExtension: true, ExtensionParameter: { } receiver } block)
        {
            return IsSchemaExtensions(block.ContainingType) && IsEngineType(receiver.Type, builder);
        }
        return method.IsStatic && method.Parameters.Length > 0 && IsSchemaExtensions(method.ContainingType) &&
            IsEngineType(method.Parameters[0].Type, builder);
    }

    private static bool IsSchemaExtensions(INamedTypeSymbol? container)
        => container?.ContainingAssembly.Name == migrationsAssembly && DisplayTypeName(container) == schemaExtensionsType;

    // SqlDatabaseEngineBuilder.AddDatabase(string name, Action<SqlDatabaseBuilder>? configure).
    private static bool IsAddDatabase(IMethodSymbol method)
    {
        return method.Name == "AddDatabase" &&
            method.Parameters.Length == 2 &&
            method.Parameters[0].Type.SpecialType == SpecialType.System_String &&
            IsEngineType(method.ContainingType, engineBuilderType);
    }

    private static string DisplayTypeName(ITypeSymbol type) => type.ToDisplayString(_typeDisplayFormat);

    private CSharpParseOptions CreateParseOptions(string? languageVersion, string? defineConstants)
    {
        LanguageVersion version = LanguageVersion.Preview;
        if (!string.IsNullOrWhiteSpace(languageVersion) &&
            !LanguageVersionFacts.TryParse(languageVersion, out version))
        {
            Error("COHDBSDK100", $"C# language version '{languageVersion}' is not recognized by the Database schema compiler.", location: null);
            version = LanguageVersion.Preview;
        }

        IEnumerable<string> symbols = (defineConstants ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new CSharpParseOptions(version, preprocessorSymbols: symbols);
    }

    private void Error(string code, string message, Location? location, string? fallbackFile = null)
    {
        _hasErrors = true;
        FileLinePositionSpan span = location?.GetLineSpan() ?? default;
        _report(new SchemaSourceDiagnostic(
            code,
            message,
            string.IsNullOrEmpty(span.Path) ? fallbackFile : span.Path,
            span.IsValid ? span.StartLinePosition.Line + 1 : 0,
            span.IsValid ? span.StartLinePosition.Character + 1 : 0));
    }

}
