using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A parsed definition which could not bind. Provisioning reads the same diagnostic
/// that execution raises, without re-running the binder or sharing a thrown exception.
/// </summary>
internal sealed class SqlStoredDefinitionFailure : SqlBoundFailure
{
    private SqlStoredDefinitionFailure(SqlExecutionException error)
        : base(() => throw new SqlExecutionException(error.Diagnostics[0].Code!, error.Message, error.InnerException))
    {
        Error = error;
    }

    internal SqlExecutionException Error { get; }

    internal static SqlStoredDefinitionFailure Create(SqlExpression expression, SqlExpressionEvaluator? scope,
        DatabaseException failure, string subject, string kind, string text, string format, DatabaseType? target = null,
        SqlCatalogTable? table = null, string? name = null, SqlFunctionVolatility? required = null)
    {
        SqlUnresolvedDefinition? unresolved = null;
        if (scope is not null && failure.Diagnostics.Count != 0)
        {
            try { unresolved = UnresolvedCall(expression, scope, subject, kind, target, failure, required); }
            catch (DatabaseException)
            {
                // Explaining a call can itself require the type that failed to bind.
                // Keep the original binding error in that case.
            }
        }
        bool call = unresolved is not null || failure.Diagnostics is [{ Code: SqlEvaluationException.UnregisteredFunctionCode }, ..];
        string code = call ? SqlEvaluationException.UnregisteredFunctionCode : SqlExecutionException.DefinitionBindingFailedCode;
        string detail = unresolved is null
            ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.DefinitionBindingFailed, subject, failure.Message)
            : unresolved.Describe().TrimEnd('.') + ".";
        string message = string.Format(CultureInfo.CurrentCulture, format, detail, text, call ? "42883" : "42P17",
            call ? ErrorMessages.RestoreFunctionRegistration : string.Empty,
            table is null ? null : SqlObjectIdentity.Quote(table.Schema) + "." + SqlObjectIdentity.Quote(table.Name),
            name is null ? null : SqlObjectIdentity.Quote(name));
        return new SqlStoredDefinitionFailure(new SqlExecutionException(code, message, failure));
    }

    private static SqlUnresolvedDefinition? UnresolvedCall(SqlExpression expression, SqlExpressionEvaluator scope,
        string subject, string kind, DatabaseType? target, DatabaseException failure, SqlFunctionVolatility? required)
    {
        if (failure is SqlPartialIndexRegistrationException registration)
        { return new SqlUnresolvedDefinition(subject, registration.Signature, registration.Reason); }
        if (failure is SqlFunctionResultMismatchException mismatch)
        {
            return Mismatch(mismatch.Call, mismatch.Returned, mismatch.Needed);
        }

        var diagnostic = failure.Diagnostics[0];
        if (diagnostic.Code is SqlEvaluationException.UnregisteredTypeCode or SqlExecutionException.DamagedDefinitionCode or "CS06059")
        { return null; }
        SqlUnresolvedDefinition? unavailable = null;
        SqlUnresolvedDefinition? incompatible = null;
        bool matchesTarget = false;
        bool domainConflict = false;
        foreach (var node in FailureInputs(expression, diagnostic))
        {
            if (node is SqlFunctionCallExpression call && scope.RecordedIdentity(call) is not null)
            {
                if (expression is not SqlSubqueryExpression && scope.Functions.Catalog.IsAggregate(call.FunctionName))
                {
                    return new SqlUnresolvedDefinition(subject, CallSignature(call), ErrorMessages.RegisteredAsAggregateReason);
                }
                SqlFunction? function;
                try { function = scope.ResolveFunction(call); }
                catch (SqlEvaluationException exception) when (exception.Code is SqlEvaluationException.FunctionSignatureMismatchCode
                    or SqlEvaluationException.AmbiguousFunctionCallCode)
                {
                    // An argument can be the changed application result. Prefer that
                    // explanation over the enclosing overload's rejection.
                    unavailable ??= Rejected(call, exception);
                    continue;
                }
                catch (DatabaseException) { continue; }
                if (function is null)
                {
                    string reason = ErrorMessages.RegistrationMissingReason;
                    if (scope.Functions.Catalog.TryGetOverloads(call.FunctionName, out _))
                    {
                        // Explain a missing identity without using a replacement overload.
                        try
                        {
                            var diagnosticScope = new SqlExpressionEvaluator(scope.Columns, null, functions: scope.Functions);
                            _ = diagnosticScope.ResolveFunction(call);
                            reason = string.Format(CultureInfo.CurrentCulture, ErrorMessages.RecordedFunctionIdentityMissing,
                                SqlDefinitionBinder.DescribeIdentity(scope.RecordedIdentity(call)!));
                        }
                        catch (SqlEvaluationException rejection) when (rejection.Code is SqlEvaluationException.FunctionSignatureMismatchCode
                            or SqlEvaluationException.AmbiguousFunctionCallCode)
                        { return Rejected(call, rejection); }
                    }
                    return new SqlUnresolvedDefinition(subject, CallSignature(call), reason);
                }
                if (function is SqlExpressionFunction { Unresolved: { } reasonText })
                { return new SqlUnresolvedDefinition(subject, CallSignature(call), reasonText); }
                if (required is { } volatility && function.Volatility < volatility)
                { return new SqlUnresolvedDefinition(subject, CallSignature(call), ErrorMessages.ImmutableRegistrationMissing); }
                if (function is SqlScalarFunction and not SqlExpressionFunction && !SqlStandardLibrary.Contains(function) &&
                    diagnostic.Code is not (SqlExecutionException.InvalidDefinitionCode or SqlEvaluationException.UnregisteredFunctionCode or SqlDefinitionBinder.DefinitionCode))
                {
                    matchesTarget |= function.ReturnType.Storage.Type == target;
                    incompatible ??= Mismatch(call, function.ReturnType.Name,
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.DefinitionResultIncompatible, failure.Message));
                }
            }
            if (diagnostic.Code is SqlEvaluationException.UnregisteredFunctionCode or "CS02080")
            {
                var type = node switch
                {
                    SqlCastExpression cast => scope.Functions.Types.Find(cast.TargetType),
                    SqlJsonFunctionExpression json => scope.JsonReturning(json),
                    _ => null,
                };
                if (type?.Check is SqlExpressionFunction { Unresolved: { } reason } check)
                {
                    return new SqlUnresolvedDefinition(subject, check.Name, reason);
                }
                domainConflict |= type is { IsDomain: true } && type.Storage.Type != target;
            }
        }
        // The catalog retains the assignment type but no historical result types.
        // If a domain and a call conflict, keep the common-type error when the
        // call still produces the column's type and the domain does not.
        return domainConflict && matchesTarget ? null : incompatible ?? unavailable;

        // Table columns in a query belong to the planner's scope. The recorded
        // signature has the parameter types even after that scope is gone.
        string CallSignature(SqlFunctionCallExpression call)
            => expression is SqlSubqueryExpression && scope.RecordedIdentity(call) is { } identity
                ? SqlDefinitionBinder.DescribeIdentity(identity, call.FunctionName) : Signature(scope, call);

        SqlUnresolvedDefinition Rejected(SqlFunctionCallExpression call, SqlEvaluationException rejection)
            => new(subject, CallSignature(call), string.Format(CultureInfo.CurrentCulture,
                rejection.Code == SqlEvaluationException.AmbiguousFunctionCallCode
                    ? ErrorMessages.OverloadSelectionAmbiguousReason : ErrorMessages.NoAcceptedOverloadReason, rejection.Message));

        SqlUnresolvedDefinition Mismatch(SqlFunctionCallExpression call, string returned, string needed)
            => new(subject, CallSignature(call),
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.RegisteredResultTypeMismatch, returned, kind, needed));
    }

    // Common-type errors point at the alternative that conflicts with the types
    // seen so far. Follow the result arms, excluding CASE conditions and calls
    // behind a CAST whose declared target supplies the result type.
    private static IEnumerable<SqlExpression> FailureInputs(SqlExpression expression, Diagnostic diagnostic)
    {
        if (diagnostic.Start is null) { return SqlViewQuery.Nodes(expression); }
        foreach (var node in SqlViewQuery.Nodes(expression))
        {
            if (diagnostic.Code == "CS02080" && Alternatives(node) is { } results && results.Any(AtFailure))
            {
                return results.TakeWhile(operand => !AtFailure(operand)).Append(results.First(AtFailure)).SelectMany(Sources);
            }
            if (AtFailure(node)) { return SqlViewQuery.Nodes(node); }
        }
        return [];

        bool AtFailure(SqlExpression node)
            => node.Location?.Start == diagnostic.Start && node.Location?.End == diagnostic.End;

        static IEnumerable<SqlExpression>? Alternatives(SqlExpression node) => node switch
        {
            SqlArrayExpression array => array.Elements,
            SqlFunctionCallExpression call when SqlStandardLibrary.IsCommonTypeForm(call.FunctionName) => call.Arguments,
            SqlCaseExpression conditional => conditional.WhenClauses.Select(branch => branch.Result)
                .Prepend(conditional.ElseResult).OfType<SqlExpression>(),
            _ => null,
        };

        static IEnumerable<SqlExpression> Sources(SqlExpression node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return Alternatives(node)?.SelectMany(Sources) ?? [node];
        }
    }

    private static string Signature(SqlExpressionEvaluator scope, SqlFunctionCallExpression call)
    {
        var signature = new StringBuilder(call.FunctionName).Append('(');
        for (int index = 0; index < call.Arguments.Count; index++)
        {
            signature.Append(index == 0 ? string.Empty : ", ").Append(call.Arguments[index] is SqlStarExpression
                ? "*"
                : SqlType.NameOf(scope.StaticTypeOf(call.Arguments[index])));
        }

        return signature.Append(')').ToString();
    }
}
