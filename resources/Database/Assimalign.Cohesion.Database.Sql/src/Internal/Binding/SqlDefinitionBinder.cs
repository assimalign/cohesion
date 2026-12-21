using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Declaration admission, dependency identity and reopen binding for SQL definitions.</summary>
internal static class SqlDefinitionBinder
{
    internal const string DefinitionCode = "CS03301";
    internal const string DependencyCode = "CS03302";
    internal const string NativeCode = "CS03303";

    internal static SqlPlanningException Refuse(string message, Location? location = null)
        => new(DefinitionCode, message, location);

    private static SqlPlanningException MissingFunction(string name, Location? location)
        => new(SqlEvaluationException.UnregisteredFunctionCode, string.Format(CultureInfo.CurrentCulture, ErrorMessages.SqlFunctionMissing, name), location);

    // Reopened definitions retain canonical fragments, not their original declaration offsets.
    private static Location FragmentLocation(string text)
        => Location.Create(1, 1 + text.Count(character => character == '\n'), 0, text.Length);
    internal static string Signature(string name, IEnumerable<SqlType> types)
        => SqlObjectIdentity.Signature(name, types.Select(TypeIdentity));
    internal static string Key(SqlFunction function)
    {
        string signature = Signature(function.Name, function.Parameters);
        return "F:" + (function.VariadicParameter is { } variadic
            ? signature[..^1] + (function.Parameters.Count == 0 ? string.Empty : ",") + "VARIADIC:" +
                TypeIdentity(variadic) + ")"
            : signature);
    }

    internal static string DescribeIdentity(string identity, string? name = null)
    {
        int start = identity.LastIndexOf('(');
        var types = identity[(start + 1)..^1].Split(',');
        for (int index = 0; index < types.Length; index++)
        {
            string token = types[index];
            bool variadic = token.StartsWith("VARIADIC:", StringComparison.Ordinal);
            bool array = token.EndsWith("[]", StringComparison.Ordinal);
            if (array) { token = token[..^2]; }
            if (int.TryParse(variadic ? token[9..] : token, NumberStyles.None, CultureInfo.InvariantCulture, out int code))
            {
                types[index] = (variadic ? "VARIADIC " : string.Empty) + SqlType.NameOf((DatabaseType)code) + (array ? "[]" : string.Empty);
            }
        }
        return (name ?? identity[3..(start - 1)].Replace("\"\"", "\"")) + "(" + string.Join(", ", types) + ")";
    }
    private static string TypeIdentity(SqlType type)
        => type.Enum is { } definition ? SqlObjectIdentity.Quote(definition.Name.ToUpperInvariant())
            : type.IsPseudo ? SqlObjectIdentity.Quote(type.Name)
            : type.Storage.ElementType is { } element ? ((int)element.Type).ToString(CultureInfo.InvariantCulture) + "[]"
            : ((int)type.Storage.Type).ToString(CultureInfo.InvariantCulture);

    internal static string TypeName(SqlType type)
        => type.IsDomain ? SqlObjectIdentity.Quote(type.Name) : type.Name;

    internal static string DomainKey(string name) => SqlObjectIdentity.Domain(name.ToUpperInvariant());
    internal static string DropTypeKey(IReadOnlyList<string> names) => string.Join(",", names.Select(DomainKey));

    internal static SqlType ResolveExpressionType(SqlCastExpression cast, SqlFunctionEnvironment environment)
    {
        if (cast.TargetType.Equals("TSVECTOR", StringComparison.OrdinalIgnoreCase)) { return SqlType.TsVector; }
        if (cast.TargetType.Equals("TSQUERY", StringComparison.OrdinalIgnoreCase)) { return SqlType.TsQuery; }
        return ResolveType(cast.TargetType, environment, cast.Location);
    }

    internal static SqlType ResolveType(string name, SqlFunctionEnvironment environment, Location? location = null)
        => environment.Types.Resolve(name, out string? error) is { } type && error is null
            ? type : throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BinderResolveTypeSqlPlanning, name, error ?? ErrorMessages.UnknownTypeDetail), location ?? FragmentLocation(name));

    internal static SqlCatalogFunction Declare(SqlCreateFunctionExpression create, SqlFunctionEnvironment environment, Collation collation,
        string? schema, SqlCatalog? catalog = null, SqlCatalogFunction? previous = null, CancellationToken cancellationToken = default)
    {
        try { return DeclareFunction(create, environment, collation, schema, catalog, previous, cancellationToken); }
        catch (ArgumentException failure) { throw Refuse(failure.Message, create.Location); }
        catch (SqlPlanningException failure) { throw failure.At(create.Location); }
    }

    private static SqlCatalogFunction DeclareFunction(SqlCreateFunctionExpression create, SqlFunctionEnvironment environment, Collation collation,
        string? schema, SqlCatalog? catalog, SqlCatalogFunction? previous, CancellationToken cancellationToken)
    {
        var types = create.Parameters.Select(parameter => ResolveType(parameter.DataType, environment, create.Location)).ToArray();
        if (create.ReturnsSet && SqlTableFunctions.IsRegistered(create.Name))
        { throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.TableFunctionNameReserved, create.Name), create.Location); }
        var resultSet = SqlFunctionResultSet.Declare(create, environment);
        var result = resultSet?.RegistrationType ?? ResolveType(create.ReturnType, environment, create.Location);
        string declaration = resultSet?.Declaration ?? TypeName(result);
        string signature = Signature(create.Name, types);
        if (create.Parameters.Select(parameter => parameter.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != types.Length)
        {
            throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BinderDeclareFunctionSqlPlanning, create.Name), create.Location);
        }
        SqlFunctionVolatility volatility = Volatility(create.Volatility, create.Location);
        if (previous is not null)
        {
            if (!previous.ReturnType.Equals(declaration, resultSet is null ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            { throw new SqlPlanningException("CS03304", string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionReturnChanged, create.Name), create.Location); }
            if (!previous.ParameterTypes.SequenceEqual(types.Select(TypeName), StringComparer.OrdinalIgnoreCase))
            { throw new SqlPlanningException("CS03306", string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionParameterTypeChanged, create.Name), create.Location); }
            for (int i = 0; i < types.Length; i++)
            {
                if (!previous.ParameterNames[i].Equals(create.Parameters[i].Name, StringComparison.Ordinal))
                { throw new SqlPlanningException("CS03305", string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionParameterChanged, previous.ParameterNames[i]), create.Location); }
            }
        }
        var placeholder = new SqlExpressionFunction(create.Name, types, result, volatility, create.IsStrict, new SqlBoundConstant(null))
        { ResultSet = resultSet };
        var collection = MergeFunctions(environment.Catalog, placeholder, create.Location, previous);
        var scopeEnvironment = new SqlFunctionEnvironment(collection, environment.Database, environment.Types);
        var columns = create.Parameters.Select((parameter, index) => new SqlCatalogColumn(parameter.Name, types[index].Storage,
            domainName: types[index].IsDomain ? types[index].Name : null) { Spatial = types[index].Spatial }).ToArray();
        HashSet<string> dependencies;
        IReadOnlyList<string> calls;
        string body;
        if (create.Body is SqlSubqueryExpression scalar && catalog is not null)
        {
            (body, calls, dependencies) = SqlPlanner.DeclareFunctionQuery(catalog, scopeEnvironment, create.Name, columns,
                scalar, volatility, cancellationToken, returnsSet: resultSet is not null);
        }
        else
        {
            var scope = new SqlExpressionEvaluator(columns, null, defaultCollation: collation, functions: scopeEnvironment,
                bindingContext: SqlBindingContext.Function, foldConstants: false);
            SqlPersistedExpression.Bind(create.Body, scope, declaring: true);
            SqlPlanner.ValidateExpression(create.Body, scope);
            _ = BindResult(create.Name, result, create.Body, scope, scopeEnvironment, collation);
            dependencies = Dependencies(create.Body, scope, volatility);
            calls = FunctionCalls(create.Body, scope);
            body = SqlPersistedExpression.Canonicalize(create.Body, string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionSubject, create.Name));
        }
        foreach (var type in (resultSet is null ? types.Append(result) : types.Concat(resultSet.Types)).Where(type => type.IsDomain))
        {
            if (UnresolvedDomainReason(type) is { } reason)
            {
                throw new SqlPlanningException(SqlEvaluationException.UnregisteredFunctionCode, reason, create.Location);
            }
            dependencies.Add(DomainKey(type.Name));
        }
        if (dependencies.Contains("F:" + signature))
        {
            throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BinderDeclareFunctionSqlPlanning2, create.Name), create.Body.Location ?? create.Location);
        }
        return new SqlCatalogFunction(previous?.Name ?? create.Name, previous?.Signature ?? signature, create.Parameters.Select(parameter => parameter.Name).ToArray(),
            types.Select(TypeName).ToArray(), declaration,
            create.Volatility, create.IsStrict, body, dependencies.Order(StringComparer.Ordinal).ToArray(),
            schema is null ? DatabaseObjectOwner.Adhoc : DatabaseObjectOwner.Schema, schema, calls);
    }

    internal static SqlCatalogDomain Declare(SqlCreateEnumExpression create, SqlFunctionEnvironment environment, string? schema)
    {
        if (environment.Types.Find(create.Name) is not null)
        {
            throw new SqlPlanningException("CS03050", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.BinderDeclareDomainSqlPlanning, create.Name), create.Location);
        }
        try { SqlTypeRules.ValidateSqlDomainName(create.Name); }
        catch (ArgumentException failure) { throw Refuse(failure.Message, create.Location); }
        return new SqlCatalogDomain(create.Name, "ENUM", null, false, null, null, [],
            schema is null ? DatabaseObjectOwner.Adhoc : DatabaseObjectOwner.Schema, schema)
            { Enum = SqlEnumDefinition.Create(create.Name, create.Labels) };
    }

    internal static SqlCatalogDomain Declare(SqlCreateDomainExpression create, SqlFunctionEnvironment environment, Collation collation, string? schema)
    {
        try { return DeclareDomain(create, environment, collation, schema); }
        catch (ArgumentException failure) { throw Refuse(failure.Message, create.Location); }
        catch (SqlPlanningException failure) { throw failure.At(create.Location); }
    }

    private static SqlCatalogDomain DeclareDomain(SqlCreateDomainExpression create, SqlFunctionEnvironment environment, Collation collation, string? schema)
    {
        if (environment.Types.Find(create.Name) is not null)
        {
            throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BinderDeclareDomainSqlPlanning, create.Name), create.Location);
        }
        var type = ResolveType(create.BaseType, environment, create.Location);
        if (type.IsDomain && !type.IsEnum && type.Spatial is null || type.IsPseudo || type.Storage.Type == DatabaseType.Array)
        {
            throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BinderDeclareDomainSqlPlanning2, create.Name), create.Location);
        }
        // The SQL factory preserves type and reserved-name checks for delimited SQL names.
        _ = SqlType.CreateSqlDomain(create.Name, type, null, null, false);
        string? literal = null;
        if (create.DefaultValue is { } value)
        {
            if (!SqlPersistedExpression.IsDefaultLiteral(value))
            {
                throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BinderDeclareDomainSqlPlanning3, create.Name), value.Location ?? create.Location);
            }
            literal = SqlPersistedExpression.Canonicalize(value, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DomainDefaultSubject, create.Name));
            if (value is not SqlLiteralExpression { LiteralType: SqlLiteralType.Null })
            {
                var column = new SqlCatalogColumn(create.Name, type.Storage, !create.IsNotNull, literal) { Enum = type.Enum, Spatial = type.Spatial };
                _ = SqlPlanExecutor.ResolveDefault(column, SqlPersistedExpression.LoadDefaultValue(literal, create.Name));
            }
        }
        string? check = null;
        IReadOnlyList<string> calls = [];
        var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (create.Check is { } predicate)
        {
            var column = new SqlCatalogColumn("VALUE", type.Storage, domainName: type.IsEnum ? type.Name : null) { Enum = type.Enum, Spatial = type.Spatial };
            var table = new SqlCatalogTable(0, SqlPlanner.DefaultSchema, create.Name, [column]);
            SqlPlanExecutor.ValidateCheck(predicate, table, collation, environment, SqlBindingContext.Domain);
            var scope = new SqlExpressionEvaluator([column], null, defaultCollation: collation, functions: environment,
                bindingContext: SqlBindingContext.Domain);
            dependencies = Dependencies(predicate, scope, SqlFunctionVolatility.Immutable);
            calls = FunctionCalls(predicate, scope);
            check = SqlPersistedExpression.Canonicalize(predicate, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DomainCheckSubject, create.Name));
        }
        if (type.IsDomain) { dependencies.Add(DomainKey(type.Name)); }
        return new SqlCatalogDomain(create.Name, type.Name, literal, create.IsNotNull, create.ConstraintName, check,
            dependencies.Order(StringComparer.Ordinal).ToArray(), schema is null ? DatabaseObjectOwner.Adhoc : DatabaseObjectOwner.Schema, schema, calls, []);
    }

    internal static SqlFunctionEnvironment Load(SqlCatalog catalog, SqlFunctionEnvironment native, CancellationToken cancellationToken)
        => Load(catalog.Functions, catalog.Domains, catalog.DefaultCollation, native, cancellationToken, catalog);

    internal static SqlFunctionEnvironment Load(SqlCatalogSnapshot catalog, SqlFunctionEnvironment native, CancellationToken cancellationToken)
        => Load(catalog.Functions, catalog.Domains, catalog.DefaultCollation, native, cancellationToken);

    internal static SqlFunctionEnvironment Load(IReadOnlyList<SqlCatalogFunction> storedFunctions, IReadOnlyList<SqlCatalogDomain> storedDomains,
        Collation collation, SqlFunctionEnvironment native, CancellationToken cancellationToken, SqlCatalog? catalog = null,
        HashSet<string>? revalidate = null)
    {
        var functions = storedFunctions.ToDictionary(function => "F:" + function.Signature, StringComparer.OrdinalIgnoreCase);
        var domains = storedDomains.ToDictionary(domain => DomainKey(domain.Name), StringComparer.OrdinalIgnoreCase);
        var views = catalog?.Views.ToDictionary(view => SqlObjectIdentity.View(view.Schema, view.Name), StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var environment = native;
        foreach (string key in functions.Keys.Concat(domains.Keys))
        {
            Visit(key);
        }
        if (!ReferenceEquals(environment, native)) { SqlWindowTemplate.Register(environment, functions, domains); }
        return environment;

        void Visit(string key)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (done.Contains(key) || !functions.ContainsKey(key) && !domains.ContainsKey(key) && views?.ContainsKey(key) != true)
            {
                return;
            }
            if (!active.Add(key))
            {
                throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlDefinitionBinderLoadSqlPlanning, key), functions.TryGetValue(key, out var recursive)
                    ? FragmentLocation(recursive.Body) : domains.TryGetValue(key, out var recursiveDomain)
                    ? FragmentLocation(recursiveDomain.CheckExpression ?? recursiveDomain.BaseType) : null);
            }
            if (views is not null && views.TryGetValue(key, out var view))
            {
                foreach (var dependency in view.Dependencies) { Visit(dependency); }
                active.Remove(key);
                done.Add(key);
                return;
            }
            functions.TryGetValue(key, out var function);
            foreach (string dependency in function is not null ? DefinitionDependencies(function) : DefinitionDependencies(domains[key]))
            {
                Visit(dependency);
            }
            if (function is not null)
            {
                var bound = Bind(function, environment, collation, cancellationToken, catalog: catalog,
                    revalidate: revalidate?.Contains(key) == true);
                environment = new SqlFunctionEnvironment(MergeFunctions(environment.Catalog, bound), native.Database, environment.Types);
            }
            else
            {
                var domain = domains[key];
                if (environment.Types.Find(domain.Name) is not null)
                {
                    throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlDefinitionBinderLoadSqlPlanning2, domain.Name), FragmentLocation(domain.CheckExpression ?? domain.BaseType));
                }
                var type = Bind(domain, environment, collation, cancellationToken, revalidate: revalidate?.Contains(key) == true);
                if (revalidate?.Contains(key) == true && type.Check is SqlExpressionFunction { Unresolved: { } reason })
                { throw Refuse(reason); }
                environment = new SqlFunctionEnvironment(environment.Catalog, native.Database,
                    new SqlTypeCatalog(environment.Types.Append(type), environment.Types.Casts));
            }
            active.Remove(key);
            done.Add(key);
        }
    }

    internal static bool CallsFunctionWithArrayOrJsonbOperators(IReadOnlyList<string> signatures, SqlFunctionEnvironment environment)
    {
        if (signatures.Count == 0) { return false; }
        foreach (var function in environment.Catalog)
        {
            if (function is SqlExpressionFunction { MayUseArrayOrJsonbOperators: true } scalar &&
                signatures.Contains(Key(scalar), StringComparer.OrdinalIgnoreCase)) { return true; }
        }
        return false;
    }

    internal static SqlExpressionFunction Bind(SqlCatalogFunction function, SqlFunctionEnvironment environment, Collation collation,
        CancellationToken cancellationToken, bool notNullCheck = false, SqlBindingContext bindingContext = SqlBindingContext.Function,
        SqlCatalog? catalog = null, bool revalidate = false, SqlCatalogDomain? domain = null)
    {
        var location = FragmentLocation(function.Body);
        var types = function.ParameterTypes.Select(type => ResolveType(type, environment, location)).ToArray();
        var resultSet = SqlFunctionResultSet.Load(function.ReturnType, environment);
        var result = resultSet?.RegistrationType ?? ResolveType(function.ReturnType, environment, location);
        if (types.Length != function.ParameterNames.Count || Signature(function.Name, types) != function.Signature)
        {
            throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlDefinitionBinderBindSqlPlanning, function.Name), location);
        }
        var expression = SqlPersistedExpression.Load(function.Body, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.FunctionSubject, function.Name));
        bool mayUseArrayOrJsonbOperators = SqlViewQuery.Nodes(expression).Any(static node =>
            SqlPlanner.MayUseArraySyntax(node) ||
            node is SqlBinaryExpression binary && SqlJsonbOperators.IsContainmentOrExistence(binary.Operator)) ||
            CallsFunctionWithArrayOrJsonbOperators(function.BodyFunctionCalls, environment) ||
            result.Check is SqlExpressionFunction { MayUseArrayOrJsonbOperators: true } ||
            types.Any(static type => type.Check is SqlExpressionFunction { MayUseArrayOrJsonbOperators: true });
        var volatility = Volatility(function.Volatility, location);
        if (expression is SqlSubqueryExpression scalar && catalog is not null)
        {
            try
            {
                if (!revalidate && SqlPlanner.UnavailableQueryCall(environment, volatility, function.BodyFunctionCalls,
                    function.Dependencies, catalog.Views) is { } missing)
                {
                    throw new SqlPlanningException(SqlEvaluationException.UnregisteredFunctionCode,
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.BinderDependenciesSqlPlanning, missing, volatility));
                }
                var query = SqlPlanner.BindFunctionQuery(catalog, environment, function, types, scalar, cancellationToken, resultSet);
                return new SqlExpressionFunction(function.Name, types, result, volatility, function.IsStrict,
                    new SqlBoundConstant(null))
                {
                    Query = query, ReadsRelation = true, ResultSet = resultSet,
                    MayUseArrayOrJsonbOperators = mayUseArrayOrJsonbOperators,
                    Nesting = SqlFunctionNesting.Measure(expression, function.BodyFunctionCalls, environment.Catalog).Max(query.ViewNesting),
                };
            }
            catch (DatabaseException failure) when (!revalidate && !SqlPlanningException.IsCollationMismatch(failure))
            {
                // Query columns belong to the query planner. Its recorded signatures
                // still identify the inputs of a failed common-type expression.
                var diagnostic = CreateScope(collation, cancellationToken);
                foreach (var (call, identity) in SqlPlanner.FunctionNodes(scalar.Select).Zip(function.BodyFunctionCalls))
                { diagnostic.PinFunction(call, identity); }
                var failed = Defer(diagnostic, failure);
                return new SqlExpressionFunction(function.Name, types, result, volatility, false, failed)
                { ReadsRelation = true, ResultSet = resultSet };
            }
        }

        // Resolve dependencies without folding. Unrelated statements can use the
        // complete environment before any collation-specific binding runs callbacks.
        var scope = CreateScope(collation, cancellationToken);
        try
        {
            if (resultSet is not null) { throw Refuse(ErrorMessages.SqlCatalogFunctionArgument, location); }
            PinCalls(expression, scope, function.BodyFunctionCalls);
            string? unavailableDomain = types.Append(result).Select(UnresolvedDomainReason).FirstOrDefault(reason => reason is not null);
            if (unavailableDomain is not null) { throw new SqlPlanningException(SqlEvaluationException.UnregisteredFunctionCode, unavailableDomain, expression.Location); }
            SqlPersistedExpression.Bind(expression, scope);
            SqlPlanner.ValidateExpression(expression, scope);
            _ = Dependencies(expression, scope, volatility, validateAlternatives: true);
            if (domain is not null)
            {
                var table = new SqlCatalogTable(0, SqlPlanner.DefaultSchema, domain.Name, scope.Columns);
                SqlPlanExecutor.ValidatePersistedPredicate(expression, table, scope);
            }
        }
        catch (DatabaseException failure) when (!revalidate && !SqlPlanningException.IsCollationMismatch(failure))
        {
            var failed = Defer(scope, failure);
            return new SqlExpressionFunction(function.Name, types, result, volatility, false, failed);
        }
        return new SqlExpressionFunction(function.Name, types, result, volatility, function.IsStrict,
            null, notNullCheck: notNullCheck, bodyCollation: collation, bindBody: BindBody)
        {
            ChecksParentDomain = bindingContext == SqlBindingContext.Domain && types[0].Check is not null,
            ReadsRelation = function.BodyFunctionCalls.Any(identity => environment.Catalog.OfType<SqlExpressionFunction>()
                .Any(callee => callee.ReadsRelation && Key(callee).Equals(identity, StringComparison.OrdinalIgnoreCase))),
            MayUseArrayOrJsonbOperators = mayUseArrayOrJsonbOperators,
            Nesting = SqlFunctionNesting.Measure(expression, function.BodyFunctionCalls, environment.Catalog),
        };

        SqlStoredDefinitionFailure Defer(SqlExpressionEvaluator evaluator, DatabaseException failure)
        {
            if (domain is not null)
            {
                string subject = domain.ConstraintName is { } name
                    ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.NamedDomainCheckSubject, name, domain.Name)
                    : string.Format(CultureInfo.CurrentCulture, ErrorMessages.DomainCheckSubject, domain.Name);
                return SqlStoredDefinitionFailure.Create(expression, evaluator, failure, subject, "CHECK", function.Body,
                    ErrorMessages.DomainCheckRepairRequired, name: domain.Name, required: volatility);
            }
            return SqlStoredDefinitionFailure.Create(expression, evaluator, failure,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionSubject, function.Name), ErrorMessages.FunctionBodyResultContext,
                function.Body, ErrorMessages.FunctionBodyRepairRequired, (result.Storage.ElementType ?? result.Storage).Type,
                name: function.Name, required: volatility);
        }

        SqlExpressionFunction.BoundBody BindBody(Collation inputCollation, CancellationToken bindingToken)
        {
            using var window = new SqlWindowBinding(environment, collectTables: true);
            var evaluator = CreateScope(inputCollation, bindingToken);
            PinCalls(expression, evaluator, function.BodyFunctionCalls);
            try
            {
                var body = bindingContext == SqlBindingContext.Domain
                    ? evaluator.BindPredicate(expression)
                    : BindResult(function.Name, result, expression, evaluator, environment, inputCollation);
                return new(body, window.Usage, window.Tables);
            }
            catch (DatabaseException failure) when (!revalidate && !SqlPlanningException.IsCollationMismatch(failure))
            {
                return new(Defer(evaluator, failure), SqlWindowUsage.KeepBase);
            }
        }

        SqlExpressionEvaluator CreateScope(Collation inputCollation, CancellationToken bindingToken)
        {
            // A parameter inherits the invocation's collation; literals retain the database default.
            // PostgreSQL: src/backend/executor/functions.c:496-505.
            var columns = function.ParameterNames.Select((name, index) => new SqlCatalogColumn(name, types[index].Storage,
                collation: (types[index].Storage.ElementType ?? types[index].Storage).Type is DatabaseType.String or DatabaseType.Character ? inputCollation : null,
                domainName: types[index].IsDomain ? types[index].Name : null) { Spatial = types[index].Spatial }).ToArray();
            return new SqlExpressionEvaluator(columns, null, defaultCollation: collation, functions: environment,
                cancellationToken: bindingToken, bindingContext: bindingContext);
        }
    }

    private static SqlBoundExpression BindResult(string name, SqlType result, SqlExpression expression,
        SqlExpressionEvaluator scope, SqlFunctionEnvironment environment, Collation collation)
    {
        var value = scope.Bind(expression);
        if (result.Enum is { } type) { return scope.BindEnum(expression, value, type); }
        if (result.Storage.Type is DatabaseType.String or DatabaseType.Character)
        { value = scope.BindTextArgument(expression, value); }
        var source = scope.StaticTypeOf(expression);
        return BindArrayResult(name, result, source, source == DatabaseType.Array ? scope.ElementOf(expression)?.Type : null,
            value, environment, collation, expression.Location) ?? value;
    }

    internal static SqlBoundCast? BindArrayResult(string name, SqlType result, DatabaseType source, DatabaseType? element,
        SqlBoundExpression? value, SqlFunctionEnvironment environment, Collation collation, Location? location)
    {
        if (source == DatabaseType.Null || source != DatabaseType.Array && result.Storage.ElementType is null) { return null; }
        if (source == DatabaseType.Array && element is not null && result.Storage.ElementType?.Type == element) { return null; }
        // InvokeCore checks the return domain after converting the storage value.
        var target = SqlType.ForStorage(result.Storage);
        var casts = environment.Types.ResolveCasts(null, target);
        if (!SqlPlanner.CanAssign(source, element, target.Storage, casts))
        {
            string actual = element is { } type ? SqlType.NameOf(type) + "[]" : SqlType.NameOf(source);
            throw Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionOutputType,
                name, 1, actual, result.Name), location);
        }
        return new SqlBoundCast(value ?? new SqlBoundColumn(0), target.Name, target, casts, environment.Database,
            collation, location, source, assignment: true);
    }

    internal static SqlType Bind(SqlCatalogDomain domain, SqlFunctionEnvironment environment, Collation collation, CancellationToken cancellationToken,
        bool revalidate = false)
    {
        if (domain.Enum is { } definition) { return SqlType.CreateEnum(definition); }
        var type = ResolveType(domain.BaseType, environment, FragmentLocation(domain.CheckExpression ?? domain.BaseType));
        SqlExpressionFunction? check = null;
        if (domain.CheckExpression is not null || domain.IsNotNull)
        {
            var function = new SqlCatalogFunction(domain.Name + "_check", Signature(domain.Name + "_check", [type]), ["VALUE"], [type.Name],
                "BOOLEAN", "IMMUTABLE", false, domain.CheckExpression ?? "TRUE", domain.Dependencies, domain.Owner, domain.OwningSchema,
                domain.CheckFunctionCalls);
            check = Bind(function, environment, collation, cancellationToken, domain.IsNotNull, SqlBindingContext.Domain,
                revalidate: revalidate, domain: domain);
        }
        return SqlType.CreateSqlDomain(domain.Name, type, check, domain.DefaultLiteral, domain.IsNotNull);
    }

    // The stored preorder vector identifies every call, including repeated and nested calls.
    // PostgreSQL stores FuncExpr.funcid and derives dependencies from it
    // (src/backend/catalog/dependency.c:2008-2013). Here normalized signatures are the identities.
    internal static IReadOnlyList<string> FunctionCalls(SqlExpression expression, SqlExpressionEvaluator scope)
    {
        var calls = new List<string>();
        Visit(expression);
        return calls;

        void Visit(SqlExpression node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node is SqlFunctionCallExpression call && !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
            {
                calls.Add(Key(scope.ResolveFunction(call) ?? throw MissingFunction(call.FunctionName, call.Location)));
            }
            foreach (var child in SqlPlanner.Children(node)) { Visit(child); }
        }
    }

    internal static void PinCalls(SqlExpression expression, SqlExpressionEvaluator scope, IReadOnlyList<string> identities)
    {
        int position = 0;
        Visit(expression);
        if (position != identities.Count) { throw Refuse(ErrorMessages.DefinitionBinderPinCallsSqlPlanning, expression.Location); }

        void Visit(SqlExpression node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node is SqlFunctionCallExpression call && !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
            {
                if (position == identities.Count || !identities[position].StartsWith("F:" + SqlObjectIdentity.Quote(call.FunctionName.ToUpperInvariant()) + "(", StringComparison.Ordinal))
                {
                    throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DefinitionBinderPinCallsSqlPlanning2, call.FunctionName), call.Location);
                }
                scope.PinFunction(call, identities[position++]);
            }
            foreach (var child in SqlPlanner.Children(node)) { Visit(child); }
        }
    }

    internal static IEnumerable<string> DefinitionDependencies(SqlCatalogFunction function)
        => function.BodyFunctionCalls.Concat(function.Dependencies.Where(key => IsDomainDependency(key) || key.StartsWith("V:", StringComparison.Ordinal)));

    internal static IEnumerable<string> DefinitionDependencies(SqlCatalogDomain domain)
        => domain.CheckFunctionCalls.Concat(domain.DefaultFunctionCalls).Concat(domain.Dependencies.Where(IsDomainDependency));

    private static bool IsDomainDependency(string key) => key.StartsWith("D:", StringComparison.Ordinal);

    internal static HashSet<string> Dependencies(SqlExpression expression, SqlExpressionEvaluator scope,
        SqlFunctionVolatility volatility, bool validateAlternatives = false)
    {
        var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Visit(expression);
        return dependencies;

        void Visit(SqlExpression node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node is SqlFunctionCallExpression call && !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
            {
                var function = scope.ResolveFunction(call) ?? throw MissingFunction(call.FunctionName, call.Location);
                if (function.Kind != SqlFunctionKind.Scalar || function.Volatility < volatility)
                {
                    throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BinderDependenciesSqlPlanning, function.Name, volatility), call.Location);
                }
                if (function is SqlExpressionFunction { Unresolved: { } reason })
                {
                    throw new SqlPlanningException(SqlEvaluationException.UnregisteredFunctionCode, string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.SqlFunctionUnresolved, function.Name, reason), call.Location);
                }
                dependencies.Add(Key(function));
            }
            if (node is SqlCastExpression cast && ResolveExpressionType(cast, scope.Functions) is { IsDomain: true } domain)
            {
                if (UnresolvedDomainReason(domain) is { } reason)
                {
                    throw new SqlPlanningException(SqlEvaluationException.UnregisteredFunctionCode, reason, cast.Location);
                }
                dependencies.Add(DomainKey(domain.Name));
            }
            if (node is SqlJsonFunctionExpression json && scope.JsonReturning(json) is { IsDomain: true } jsonDomain)
            {
                if (UnresolvedDomainReason(jsonDomain) is { } reason)
                { throw new SqlPlanningException(SqlEvaluationException.UnregisteredFunctionCode, reason, json.Location); }
                dependencies.Add(DomainKey(jsonDomain.Name));
            }
            foreach (var child in SqlPlanner.Children(node))
            {
                Visit(child);
            }
            // Resolve alternatives before publishing the callee to other SQL bodies.
            // This pass infers types only. Collation-specific folding stays deferred.
            if (validateAlternatives && (node is SqlCaseExpression ||
                node is SqlFunctionCallExpression form && SqlStandardLibrary.IsCommonTypeForm(form.FunctionName)))
            {
                _ = scope.StaticTypeOf(node);
            }
        }
    }

    internal static bool HasUnavailableCall(SqlExpression expression, SqlExpressionEvaluator scope,
        SqlFunctionVolatility? requiredVolatility = null)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlFunctionCallExpression call && !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
        {
            try
            {
                var function = scope.ResolveFunction(call);
                // A recorded signature can still exist after its registration weakens. The stored
                // definition then remains readable, but cannot run under its original contract.
                if (function is null or SqlExpressionFunction { Unresolved: not null } ||
                    requiredVolatility is { } volatility && (function.Kind != SqlFunctionKind.Scalar || function.Volatility < volatility))
                {
                    return true;
                }
            }
            catch (DatabaseException) { return true; }
        }
        if (expression is SqlCastExpression cast && scope.Functions.Types.Resolve(cast.TargetType, out string? error) is { } target && error is null &&
            UnresolvedDomainReason(target) is not null)
        {
            return true;
        }
        if (expression is SqlJsonFunctionExpression json && UnresolvedDomainReason(scope.JsonReturning(json)) is not null)
        { return true; }
        return SqlPlanner.Children(expression).Any(child => HasUnavailableCall(child, scope, requiredVolatility));
    }

    private static string? UnresolvedDomainReason(SqlType type)
        => type.Check is SqlExpressionFunction { Unresolved: { } reason }
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.UnresolvedDomainCheck, type.Name, reason) : null;

    internal static SqlFunctionVolatility Volatility(string value, Location? location = null) => value switch
    {
        "IMMUTABLE" => SqlFunctionVolatility.Immutable,
        "STABLE" => SqlFunctionVolatility.Stable,
        "VOLATILE" => SqlFunctionVolatility.Volatile,
        _ => throw Refuse(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DefinitionBinderVolatilitySqlPlanning, value), location ?? FragmentLocation(value)),
    };

    private static SqlFunctionCatalog MergeFunctions(SqlFunctionCatalog existing, SqlFunction function, Location? location = null, SqlCatalogFunction? previous = null)
    {
        try
        {
            var collection = new SqlFunctionCollection(null);
            foreach (var native in existing.Where(candidate => !SqlStandardLibrary.Contains(candidate)))
            {
                if (previous is not null && native is SqlExpressionFunction &&
                    Key(native).Equals("F:" + previous.Signature, StringComparison.OrdinalIgnoreCase)) { continue; }
                collection.Add(native);
            }
            collection.Add(function);
            return collection.Freeze();
        }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException)
        {
            throw new SqlPlanningException(SqlExecutionException.DuplicateFunctionCode, failure.Message,
                location ?? FragmentLocation(function.Name), failure);
        }
    }
}
