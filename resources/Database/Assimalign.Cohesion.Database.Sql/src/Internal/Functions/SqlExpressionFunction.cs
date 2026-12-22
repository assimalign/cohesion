using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A SQL body, bound once per input collation, called through the same ABI as native scalar functions.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlExpressionFunction {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExpressionFunction.DebugView))]
internal sealed class SqlExpressionFunction : SqlScalarFunction
{
    // The overload graph binds in dependency order. Each edge combines its
    // callee's completed summary, so a shared subtree is visited only once.
    internal sealed record BoundBody(SqlBoundExpression Expression, SqlWindowUsage WindowUsage, HashSet<string>? Tables = null);

    private readonly SqlBoundExpression? _body;
    private readonly SqlBindingEntry<BoundBody>? _defaultBody;
    private readonly Collation? _bodyCollation;
    private readonly Func<Collation, CancellationToken, BoundBody>? _bindBody;
    private readonly ConcurrentDictionary<Collation, SqlBindingEntry<BoundBody>> _bodies = new();
    private readonly SqlCatalogColumn _result;
    private readonly DatabaseType _resultCheckTarget;
    private readonly bool _notNullCheck;
    private readonly string? _unresolved;

    internal SqlExpressionFunction(string name, SqlType[] parameters, SqlType returnType,
        SqlFunctionVolatility volatility, bool strict, SqlBoundExpression? body, string? unresolved = null, bool notNullCheck = false,
        Collation? bodyCollation = null, Func<Collation, CancellationToken, BoundBody>? bindBody = null)
        : base(name, parameters, returnType, volatility,
            strict ? SqlNullBehavior.ReturnsNullOnNullInput : SqlNullBehavior.CalledOnNullInput)
    {
        _body = body;
        _bodyCollation = bodyCollation;
        _bindBody = bindBody;
        if (body is null)
        {
            _defaultBody = new SqlBindingEntry<BoundBody>(token => bindBody!(bodyCollation!, token));
        }
        _result = new SqlCatalogColumn(name, returnType.Storage) { Enum = returnType.Enum, Spatial = returnType.Spatial };
        _resultCheckTarget = returnType.Check is { } check && SqlFunctionResolver.CoercionTargets(check, 1) is { } targets
            ? targets[0] : DatabaseType.Null;
        _notNullCheck = notNullCheck;
        _unresolved = unresolved;
    }

    internal SqlStoredDefinitionFailure? BindingFailure => (_body ?? _defaultBody?.Value?.Expression) as SqlStoredDefinitionFailure;
    // Callers report their own object, repair and SQLSTATE. Pass on only the cause.
    internal string? Unresolved => _unresolved ?? BindingFailure?.Error.InnerException?.Message;
    internal SqlFunctionNesting Nesting { get; init; }
    internal SqlFunctionQuery? Query { get; init; }
    internal SqlFunctionResultSet? ResultSet { get; init; }
    internal bool ChecksParentDomain { get; init; }
    internal bool ReadsRelation { get; init; }
    internal bool MayUseArrayOrJsonbOperators { get; init; }

    // Scope discovery must never compile a second collation or wait for a callback.
    internal SqlBoundExpression? PreparedBody(Collation collation)
        => _body ?? PreparedBinding(collation)?.Expression;

    private BoundBody? PreparedBinding(Collation collation)
        => ReferenceEquals(collation, _bodyCollation) ? _defaultBody?.Value
            : _bodies.TryGetValue(collation, out var entry) ? entry.Value : null;

    internal void IncludeBinding(Collation collation)
    {
        if (Query is { } query) { SqlWindowBinding.Include(query.WindowUsage, query.Tables); }
        else if (PreparedBinding(collation) is { } body) { SqlWindowBinding.Include(body.WindowUsage, body.Tables); }
        else { SqlWindowBinding.Include(SqlWindowUsage.KeepBase); }
    }

    // Fixed call collations prepare this during binding. Deferred collations use the same cache.
    // Coordinate only this collation. Other variants never wait on its application callbacks.
    internal SqlBoundExpression PrepareBody(Collation collation, CancellationToken cancellationToken)
    {
        if (ReturnType.Check is SqlExpressionFunction resultCheck)
        {
            resultCheck.PrepareBody(collation, cancellationToken);
        }
        if (_bindBody is null || ReferenceEquals(collation, _bodyCollation))
        {
            return _body ?? _defaultBody!.Get(cancellationToken).Expression;
        }
        if (_bodies.TryGetValue(collation, out var body))
        {
            return body.Get(cancellationToken).Expression;
        }
        return _bodies.GetOrAdd(collation, key => new SqlBindingEntry<BoundBody>(token => _bindBody(key, token)))
            .Get(cancellationToken).Expression;
    }

    protected override SqlValue InvokeCore(scoped in SqlArguments arguments)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        arguments.Context.CancellationToken.ThrowIfCancellationRequested();
        // A SQL domain check is called directly on the converted value. Run the
        // inherited check first, including on NULL. SQL CHECK accepts UNKNOWN.
        if (ChecksParentDomain && ParameterAt(0).Check!.InvokeResolved(arguments[0].ToObject(), DatabaseType.Null,
            arguments.Context.Database, arguments.Context.Collation, arguments.Context.CancellationToken) is false)
        {
            return SqlValue.FromObject(false);
        }
        if (_notNullCheck && arguments.IsNull(0))
        {
            return SqlValue.FromObject(false);
        }
        var frame = new object?[arguments.Count];
        for (int index = 0; index < frame.Length; index++)
        {
            frame[index] = arguments[index].ToObject();
        }
        object? result;
        try
        {
            result = Query is { } query
                ? SqlPlanExecutor.InvokeFunctionQuery(query, frame, arguments.Context.Collation, arguments.Context.CancellationToken)
                : SqlExpressionEvaluator.ForExecution(null, arguments.Context.CancellationToken, transactionStart: arguments.Context.TransactionStart)
                    .Evaluate(PrepareBody(arguments.Context.Collation, arguments.Context.CancellationToken), frame);
        }
        catch (DatabaseException failure) { throw SqlExecutionException.FromPersisted(failure); }
        result = SqlPlanExecutor.CoerceForColumn(result, _result);
        CheckDomain(ReturnType, result, arguments.Context);
        return SqlValue.FromObject(result);
    }
    private void CheckDomain(SqlType type, object? value, scoped in SqlFunctionContext context)
    {
        if (type.IsDomain && type.Check is { } check && (value is not null || check.NullBehavior == SqlNullBehavior.CalledOnNullInput)
            && check.InvokeResolved(value, _resultCheckTarget, context.Database, context.Collation, context.CancellationToken) is false)
        {
            throw new SqlConstraintViolationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionResultDomainViolation, Name, type.Name),
                type.Name, string.Empty, "DOMAIN");
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlExpressionFunction _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExpressionFunction value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Sql.SqlFunctionKind Kind => _target.Kind;
        public global::Assimalign.Cohesion.Database.Sql.SqlType? VariadicParameter => _target.VariadicParameter;
        public global::Assimalign.Cohesion.Database.Sql.SqlType ReturnType => _target.ReturnType;
        public global::Assimalign.Cohesion.Database.Sql.SqlFunctionVolatility Volatility => _target.Volatility;
        public global::Assimalign.Cohesion.Database.Sql.SqlNullBehavior NullBehavior => _target.NullBehavior;
        public bool IsNeverNull => _target.IsNeverNull;
    }
}
