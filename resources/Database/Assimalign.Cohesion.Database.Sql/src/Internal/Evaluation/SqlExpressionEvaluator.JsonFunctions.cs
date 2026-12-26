using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

using Assimalign.Cohesion.Database.Execution.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    internal SqlType JsonReturning(SqlJsonFunctionExpression json)
        => json.ReturningType is { } builtIn ? SqlType.ForStorage(builtIn)
            : json.Returning is { } name ? _functions.Types.Resolve(name, out _) ?? throw SqlEvaluationException.UnknownType(name, "RETURNING")
            : json.Kind == SqlJsonFunctionKind.Exists ? SqlType.Boolean : json.Kind == SqlJsonFunctionKind.Query ? SqlType.Jsonb : SqlType.Text;

    internal static SqlJsonPath? BindJsonPath(SqlJsonFunctionExpression json, IReadOnlyDictionary<string, object?>? parameters)
    {
        object? path = json.Path switch
        {
            SqlLiteralExpression { LiteralType: SqlLiteralType.String } literal => literal.Value,
            SqlParameterExpression parameter when parameters?.TryGetValue(ParameterBindings.BareName(parameter.ParameterName), out var value) == true => value,
            _ => throw new SqlPlanningException("CS01068", ErrorMessages.JsonPathConstantRequired, json.Path.Location),
        };
        if (path is null) { return null; }
        if (path is SqlCharacter character) { path = character.Text; }
        if (path is not string text) { throw new SqlPlanningException("CS01069", ErrorMessages.JsonFunctionSignature, json.Path.Location); }
        try { return SqlJsonPath.Parse(text, json.Path.Location, literal: json.Path is SqlLiteralExpression); }
        catch (SqlExecutionException failure) { throw failure.At(json.Path.Location); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindJsonFunction(SqlJsonFunctionExpression json, out SqlCollationCandidate collation, bool statisticsInput)
    {
        var path = BindJsonPath(json, _parameters);
        var types = new Dictionary<SqlExpression, DatabaseType>();
        var contextType = JsonOperandType(json.Context, types: types);
        if (contextType is not (DatabaseType.String or DatabaseType.Character or DatabaseType.Json or DatabaseType.JsonBinary or DatabaseType.Null))
        { throw new SqlPlanningException("CS01069", ErrorMessages.JsonFunctionSignature, json.Context.Location); }
        var context = BindJsonInput(json.Context, out _, statisticsInput, types);
        var passing = json.Passing.Count == 0 ? [] : new (SqlBoundExpression Value, DatabaseType Type, int? DecimalScale)[json.Passing.Count];
        for (int index = 0; index < passing.Length; index++)
        {
            var argument = json.Passing[index].Value;
            var type = JsonOperandType(argument, types: types);
            passing[index] = (BindJsonInput(argument, out _, statisticsInput, types),
                type, type == DatabaseType.Decimal ? OutputTypeInfo(argument)?.Scale : null);
        }
        var target = JsonReturning(json);
        var casts = _functions.Types.ResolveCasts(null, target);
        if (_bindingContext == SqlBindingContext.IndexPredicate || IsVirtualGeneration)
        { SqlPartialIndexPredicate.ValidateConversions(casts, target, json, this, json.Location, inputType: DatabaseType.String); }
        var conversion = new SqlBoundCast(new SqlBoundConstant(null), target.Name, target,
            casts, _functions.Database, _defaultCollation, json.Location, DatabaseType.String, assignment: true);
        collation = new SqlCollationCandidate(_defaultCollation, 1);
        var empty = BindDefault(json.EmptyDefault);
        var error = BindDefault(json.ErrorDefault);
        return new SqlBoundJsonFunction(json, context, path, passing, conversion, empty, error);

        SqlBoundExpression? BindDefault(SqlExpression? syntax)
        {
            if (syntax is null) { return null; }
            ValidateDefault(syntax);
            var defaultTypes = new Dictionary<SqlExpression, DatabaseType>();
            var sourceType = JsonOperandType(syntax, types: defaultTypes);
            var value = BindJsonInput(syntax, out var candidate, statisticsInput, defaultTypes);
            if (target.Storage.Type is DatabaseType.String or DatabaseType.Character && candidate.Collation is { } declared && declared != _defaultCollation)
            { throw new SqlPlanningException("CS01069", ErrorMessages.JsonFunctionSignature, syntax.Location); }
            var conversions = ResolveExpressionCasts(syntax, SourceDomain(syntax), target, syntax.Location);
            if (sourceType is not (DatabaseType.Null or DatabaseType.JsonBinary or DatabaseType.Boolean) && sourceType != target.Storage.Type &&
                conversions[(int)SqlCastConverter.DispatchType(sourceType, sourceType)] is null)
            { throw new SqlPlanningException("CS01069", ErrorMessages.JsonFunctionSignature, syntax.Location); }
            var cast = new SqlBoundCast(value, target.Name, target, conversions,
                _functions.Database, _defaultCollation, syntax.Location, sourceType, assignment: true);
            // PostgreSQL parse_coerce.c:232-360 and clauses.c:4222-4278 leave
            // constrained CoerceToDomain nodes for the selected runtime branch.
            var inputTarget = target.IsDomain ? SqlType.ForStorage(target.Storage) : target;
            var inputCast = target.IsDomain ? new SqlBoundCast(value, target.Name, inputTarget,
                _functions.Types.ResolveCasts(null, inputTarget), _functions.Database, _defaultCollation,
                syntax.Location, sourceType, assignment: true) : cast;
            if (syntax is SqlLiteralExpression { LiteralType: SqlLiteralType.String } literal && target.Storage.Type == DatabaseType.JsonBinary)
            {
                var work = SqlJsonPathExecution.ForExpression(_cancellationToken);
                using var evaluation = work.BeginEvaluation();
                long reserved = work.Reserved;
                try
                {
                    work.Reserve(literal.Value.Length * 12L + 256);
                    using var document = SqlJsonAccess.ReadExtraction(literal.Value);
                    string normalized = SqlJsonSerialization.Render([document.RootElement], false, work);
                    work.ReserveConversion(target, normalized);
                    var converted = ConvertJsonInput(normalized, inputCast, _cancellationToken);
                    return target.IsDomain ? cast : new SqlBoundConstant(converted);
                }
                finally { work.ReleaseTo(reserved); }
            }
            if (syntax is SqlLiteralExpression { LiteralType: SqlLiteralType.String } textLiteral)
            {
                var work = SqlJsonPathExecution.ForExpression(_cancellationToken);
                long reserved = work.Reserved;
                try
                {
                    work.ReserveConversion(target, textLiteral.Value);
                    var converted = ConvertJsonInput(textLiteral.Value, inputCast, _cancellationToken);
                    return target.IsDomain ? cast : new SqlBoundConstant(converted);
                }
                finally { work.ReleaseTo(reserved); }
            }
            return cast;
        }
        void ValidateDefault(SqlExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlColumnReferenceExpression or SqlSubqueryExpression or SqlExistsExpression or SqlWindowExpression
                or SqlQuantifiedComparisonExpression or SqlInExpression { Subquery: not null }
                || expression is SqlFunctionCallExpression call && _functions.Catalog.IsAggregate(call.FunctionName))
            { throw new SqlPlanningException("CS01069", ErrorMessages.JsonFunctionSignature, expression.Location); }
            foreach (var child in SqlPlanner.Children(expression)) { ValidateDefault(child); }
        }
    }

    private object? EvaluateJsonFunction(SqlBoundJsonFunction bound, object?[] row,
        JsonElement item = default, SqlBoundJsonFunction? table = null, object?[]? inputs = null)
    {
        var json = bound.Syntax;
        // A table column starts from the already admitted row item. A domain
        // over JSON is known to be a query column only after type resolution.
        var kind = table is not null && json.Kind == SqlJsonFunctionKind.Value &&
            bound.Conversion.Target.Storage.Type is DatabaseType.Json or DatabaseType.JsonBinary
            ? SqlJsonFunctionKind.Query : json.Kind;
        // PostgreSQL execExpr.c:4762-4789,4817-4865: NULL skips path execution,
        // then undergoes domain coercion. Input conversion precedes path handling.
        var input = table is null ? EvaluateCore(bound.Context, row) : null;
        if (table is null && input is null && !bound.Conversion.Target.IsDomain) { return null; }
        var work = SqlJsonPathExecution.ForExpression(_cancellationToken);
        using var evaluation = work.BeginEvaluation();
        long reserved = work.Reserved;
        long retained = work.Retained;
        try
        {
            if (table is null && input is null) { return NullInput(); }
            using var source = input is null ? null : ReadJsonPathContext(input, work);
            if (bound.Path is null) { return NullInput(); }
            var variables = JsonVariables(table ?? bound, row, work, inputs);
            List<JsonElement> items;
            object? result;
            try
            {
                var target = bound.Conversion.Target;
                bool renderTemporal = kind == SqlJsonFunctionKind.Query || kind == SqlJsonFunctionKind.Value &&
                    (target.Storage.Type is DatabaseType.Json or DatabaseType.JsonBinary) && !target.IsDomain;
                items = bound.Path.Evaluate(source?.RootElement ?? item, work, kind == SqlJsonFunctionKind.Exists, variables,
                    out var firstTemporal, renderTemporal);
                if (kind == SqlJsonFunctionKind.Exists) { return Exists(items.Count != 0); }
                if (items.Count == 0) { result = null; }
                else
                {
                    bool wrap = kind == SqlJsonFunctionKind.Query && (json.Wrapper == SqlJsonWrapper.Unconditional
                        || json.Wrapper == SqlJsonWrapper.Conditional && items.Count > 1);
                    if (!wrap && (items.Count != 1 || kind == SqlJsonFunctionKind.Value && items[0].ValueKind is JsonValueKind.Object or JsonValueKind.Array))
                    { throw new SqlExecutionException("CS05093", ErrorMessages.JsonPathCardinality); }
                    result = ConvertResult(items, wrap, firstTemporal);
                }
            }
            catch (DatabaseException failure) when (HandlesJsonError(failure))
            { return Behavior(json.OnError, bound.ErrorDefault, failure); }
            // ERROR ON EMPTY and default evaluation/coercion errors are outside
            // ON ERROR (execExprInterp.c:5047-5089,5266-5304).
            return items.Count == 0 ? Behavior(json.OnEmpty, bound.EmptyDefault,
                new SqlExecutionException("CS02083", ErrorMessages.JsonPathEmpty)) : result;
        }
        catch (SqlExecutionException failure) { throw failure.At(json.Location); }
        finally { work.ReleaseTo(reserved); work.ReleaseRetainedTo(retained); }

        object? NullInput()
        {
            try { return Convert(null); }
            catch (DatabaseException failure) when (HandlesJsonError(failure))
            { return Behavior(json.OnError, bound.ErrorDefault, failure); }
        }

        object? ConvertResult(IReadOnlyList<JsonElement> items, bool wrap, object? firstTemporal)
        {
            var target = bound.Conversion.Target.Storage.Type;
            bool jsonTarget = target is DatabaseType.Json or DatabaseType.JsonBinary;
            string? text;
            if (kind == SqlJsonFunctionKind.Value && items[0].ValueKind == JsonValueKind.Null)
            { return Convert(null); }
            if (kind == SqlJsonFunctionKind.Value && (!jsonTarget || bound.Conversion.Target.IsDomain))
            {
                var scalar = items[0];
                text = firstTemporal is not null ? SqlJsonPath.TemporalOutput(firstTemporal, target) : scalar.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => scalar.GetString(),
                    JsonValueKind.True => bound.Conversion.Target.Check is null ? "t" : "true",
                    JsonValueKind.False => bound.Conversion.Target.Check is null ? "f" : "false",
                    JsonValueKind.Number => SqlJsonSerialization.Number(scalar.GetRawText(), work),
                    _ => scalar.GetRawText(),
                };
            }
            else if (!wrap && json.OmitQuotes && items[0].ValueKind == JsonValueKind.String) { text = items[0].GetString(); }
            else { text = SqlJsonSerialization.Render(items, wrap, work); }
            // json_populate_type uses scalar input conversion; JSON_VALUE does
            // the same I/O conversion even for a numeric-looking JSON string.
            return Convert(text);
        }
        // ExecEvalJsonCoercion special-cases INTEGER and its domains.
        object? Exists(bool found)
        {
            var target = bound.Conversion.Target;
            if (target.Storage.Type == DatabaseType.Boolean && !target.IsDomain) { return Box(found); }
            return Convert(target.Storage.Type == DatabaseType.Int32 ? found ? "1" : "0" : found ? "true" : "false");
        }
        object? Behavior(SqlJsonBehavior behavior, SqlBoundExpression? expression, DatabaseException failure)
            => behavior switch
            {
                SqlJsonBehavior.Error => throw failure,
                SqlJsonBehavior.Default => Default(expression!),
                SqlJsonBehavior.True => Exists(true),
                SqlJsonBehavior.False => Exists(false),
                SqlJsonBehavior.EmptyArray => Convert("[]"),
                SqlJsonBehavior.EmptyObject => Convert("{}"),
                _ => Convert(null),
            };
        object? Default(SqlBoundExpression expression)
        {
            if (expression is SqlBoundCast { SourceType: DatabaseType.Boolean } boolean &&
                (boolean.Casts[(int)DatabaseType.Boolean] is not { } selected || SqlStandardCasts.Contains(selected)))
            {
                var booleanValue = EvaluateCore(boolean.Operand, row);
                string? booleanText = booleanValue is bool flag ? bound.Conversion.Target.Storage.Type == DatabaseType.Int32
                    ? flag ? "1" : "0" : flag ? "true" : "false" : null;
                return Convert(booleanText);
            }
            if (expression is not SqlBoundCast { SourceType: DatabaseType.JsonBinary } cast)
            {
                if (expression is SqlBoundCast conversion)
                {
                    var defaultInput = EvaluateCore(conversion.Operand, row);
                    if (defaultInput is not null && conversion.Target.Storage.Type == DatabaseType.JsonBinary &&
                        conversion.SourceType is DatabaseType.String or DatabaseType.Character or DatabaseType.Json)
                    {
                        string raw = SqlJsonAccess.TextInput(defaultInput, "JSON DEFAULT");
                        work.Reserve(raw.Length * 12L + 256);
                        using var parsed = SqlJsonAccess.ReadExtraction(raw);
                        defaultInput = SqlJsonSerialization.Render([parsed.RootElement], false, work);
                    }
                    work.ReserveConversion(conversion.Target, defaultInput);
                    return SqlBinaryValue.CopyShared(ConvertJsonInput(defaultInput, conversion, _cancellationToken));
                }
                var result = EvaluateCore(expression, row);
                work.ReserveConversion(bound.Conversion.Target, result);
                return SqlBinaryValue.CopyShared(result);
            }
            var value = EvaluateCore(cast.Operand, row);
            if (value is null) { return Convert(null); }
            if (value is SqlJsonbValue jsonbDefault) { value = jsonbDefault.Text; }
            work.Reserve(value is byte[] binary ? binary.LongLength * 6 + 256 : ((string)value).Length * 12L + 256);
            using var source = SqlJsonAccess.ReadExtraction(value);
            bool coercion = cast.Target.Storage.Type != DatabaseType.JsonBinary || cast.Target.IsDomain;
            string text = coercion && (kind == SqlJsonFunctionKind.Value || json.OmitQuotes) && source.RootElement.ValueKind == JsonValueKind.String
                ? source.RootElement.GetString()! : SqlJsonSerialization.Render([source.RootElement], false, work);
            return Convert(text);
        }
        object? Convert(string? text)
        {
            work.ReserveConversion(bound.Conversion.Target, text);
            return ConvertJsonInput(text, bound.Conversion, _cancellationToken);
        }
    }

    private Dictionary<string, SqlJsonPath.Variable>? JsonVariables(SqlBoundJsonFunction bound,
        object?[] row, SqlJsonPathExecution work, object?[]? inputs)
    {
        Dictionary<string, SqlJsonPath.Variable>? variables = null;
        if (bound.Passing.Length != 0)
        {
            work.Reserve(128L + bound.Passing.Length * 128L);
            variables = new Dictionary<string, SqlJsonPath.Variable>(StringComparer.Ordinal);
            for (int index = 0; index < bound.Passing.Length; index++)
            {
                work.Visit();
                var syntax = bound.Syntax.Passing[index];
                var argument = bound.Passing[index];
                var value = inputs is null ? EvaluateCore(argument.Value, row) : inputs[index];
                // PostgreSQL evaluates every argument, then resolves a name
                // to its first occurrence in the ordered argument list.
                if (!variables.ContainsKey(syntax.Name))
                { variables.Add(syntax.Name, new SqlJsonPath.Variable(value, argument.Type, argument.DecimalScale, syntax.Value.Location)); }
            }
        }
        return variables;
    }

    private static bool HandlesJsonError(DatabaseException failure)
    {
        foreach (var diagnostic in failure.Diagnostics)
        {
            if (diagnostic.Code is "CS02093" or "CS02095") { return false; }
            if (diagnostic.Code == "CS05093") { return true; }
            if (diagnostic.Code?.StartsWith("CS02", StringComparison.Ordinal) == true || diagnostic.Code == "CS03038") { return true; }
        }
        return false;
    }

    internal static void ValidateJsonPassingContext(object input, SqlBoundJsonFunction json, System.Threading.CancellationToken token)
    {
        // A correlated PASSING query can execute SQL before the synchronous
        // path evaluator runs. Admit the context before starting that query.
        var work = SqlJsonPathExecution.ForExpression(token);
        using var evaluation = work.BeginEvaluation();
        long mark = work.Reserved;
        try { using var source = ReadJsonPathContext(input, work); }
        catch (SqlExecutionException failure) { throw failure.At(json.Syntax.Location); }
        finally { work.ReleaseTo(mark); }
    }

    private static JsonDocument ReadJsonPathContext(object input, SqlJsonPathExecution work)
    {
        if (input is SqlJsonbValue jsonb) { input = jsonb.Text; }
        else if (input is not byte[]) { input = SqlJsonAccess.TextInput(input, "SQL/JSON"); }
        work.Reserve(input is byte[] bytes ? bytes.LongLength * 6 + 256 : ((string)input).Length * 12L + 256);
        var source = SqlJsonAccess.ReadExtraction(input);
        // JSONB admission checks every input value, including overwritten duplicate members.
        try { SqlJsonSerialization.ValidateInput(input, source.RootElement, work); return source; }
        catch { source.Dispose(); throw; } // Ownership transfers only after validation.
    }

    private static object? ConvertJsonInput(object? value, SqlBoundCast cast, System.Threading.CancellationToken token)
    {
        if (value is string or SqlCharacter && cast.Target.Storage.Type is
            DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64 &&
            cast.Casts[(int)(value is SqlCharacter ? DatabaseType.Character : DatabaseType.String)] is { } integerCast && SqlStandardCasts.Contains(integerCast))
        {
            // json_populate_type and VALUE's I/O route call integer input, which
            // rejects decimal/exponent spelling even when the value is integral
            // (numutils.c:422-467; execExprInterp.c:4998-5039).
            string text = value is SqlCharacter character ? character.Text : (string)value;
            if (text.IndexOfAny(['.', 'e', 'E']) >= 0) { throw InvalidJsonInput(cast); }
        }
        // PostgreSQL bool.c:29-116 accepts unique prefixes and 1/0. SQL/JSON's
        // own boolout also produces t/f. Preserve application cast overrides.
        if (value is string or SqlCharacter && cast.Target.Storage.Type == DatabaseType.Boolean &&
            cast.Casts[(int)(value is SqlCharacter ? DatabaseType.Character : DatabaseType.String)] is { } conversion && SqlStandardCasts.Contains(conversion))
        {
            string text = value is SqlCharacter character ? character.Text : (string)value;
            var input = text.AsSpan().Trim(" \t\r\n\v\f");
            if (!SqlJsonPathNumber.TryParseBoolean(input, out bool yes))
            { throw InvalidJsonInput(cast); }
            string normalized = yes ? "true" : "false";
            value = value is SqlCharacter ? new SqlCharacter(normalized) : normalized;
        }
        return SqlCastConverter.Convert(value, cast, token);
    }

    private static SqlEvaluationException InvalidJsonInput(SqlBoundCast cast)
    {
        var failure = new InvalidCastException(ErrorMessages.SqlStandardCastsCreateInvalidCast);
        return SqlEvaluationException.CastValueFailed(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.SqlCastConverterConvertSqlEvaluation, SqlType.NameOf(DatabaseType.String), cast.TargetText, failure.Message), failure);
    }
}
