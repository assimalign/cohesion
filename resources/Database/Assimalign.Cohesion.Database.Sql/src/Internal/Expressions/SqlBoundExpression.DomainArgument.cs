using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A function argument's domain coercion, evaluated before the function's STRICT dispatch.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlBoundDomainArgument")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundDomainArgument.DebugView))]
internal sealed class SqlBoundDomainArgument : SqlBoundExpression
{
    private readonly SqlType _domain;
    private readonly SqlCatalogColumn _column;
    private readonly string _functionName;
    private readonly SqlBoundCollation _collation;
    private readonly DatabaseName _database;
    private readonly DatabaseType _checkTarget;

    internal SqlBoundDomainArgument(SqlBoundExpression operand, SqlType domain, string functionName,
        SqlBoundCollation collation, DatabaseName database, CancellationToken cancellationToken) : base(SqlBoundExpressionKind.DomainArgument)
    {
        Operand = operand;
        _domain = domain;
        _column = new SqlCatalogColumn(domain.Name, domain.Storage) { Enum = domain.Enum, Spatial = domain.Spatial };
        _functionName = functionName;
        _collation = collation;
        _database = database;
        _checkTarget = domain.Check is { } check && SqlFunctionResolver.CoercionTargets(check, 1) is { } targets
            ? targets[0] : DatabaseType.Null;
        if (domain.Check is SqlExpressionFunction expression && collation.IsFixed)
        {
            expression.PrepareBody(collation.Resolve(null), cancellationToken);
        }
    }

    internal SqlBoundExpression Operand { get; }
    internal SqlScalarFunction? Check => _domain.Check;
    internal Collation? FixedCollation => _collation.IsFixed ? _collation.Resolve(null) : null;

    internal bool HasSameCoercion(SqlBoundDomainArgument other)
        => ReferenceEquals(_domain, other._domain) && _checkTarget == other._checkTarget &&
            _collation.IsFixed && other._collation.IsFixed && _collation.Resolve(null) == other._collation.Resolve(null);

    internal object? Coerce(object? value, SqlSubqueryValues? subqueries, CancellationToken cancellationToken)
    {
        // PostgreSQL builds CoerceToDomain into the argument before strict dispatch:
        // parse_coerce.c:699-723 and execExpr.c:2752-2791. NULL must reach a NOT NULL domain check.
        value = SqlPlanExecutor.CoerceForColumn(value, _column);
        if (_domain.Check is { } check && (value is not null || check.NullBehavior == SqlNullBehavior.CalledOnNullInput)
            && check.InvokeResolved(value, _checkTarget, _database, _collation.Resolve(subqueries), cancellationToken) is false)
        {
            throw new SqlConstraintViolationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionArgumentDomainViolation, _functionName, _domain.Name),
                _domain.Name, string.Empty, "DOMAIN");
        }
        return value;
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundDomainArgument value)
        {
            _ = value;
        }
    }
}
