using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql.Language;

using Result = Assimalign.Cohesion.Database.DatabasePrincipalStore.Result;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A single execution of user DDL. Only the verifier crosses the DDL admission boundary.
/// </summary>
[DebuggerDisplay("SQL user change")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlUserChange
{
    private readonly DatabasePrincipalName _name;
    private readonly SqlQueryCommandType _command;
    private readonly DatabaseRole? _role;
    private readonly DatabasePrincipalOrigin? _origin;
    private readonly DatabasePasswordVerifier? _password;
    private readonly bool _guard;

    private SqlUserChange(DatabasePrincipalBuilder builder, SqlQueryCommandType command, DatabaseRole? role, bool guard)
    {
        _name = builder.Name;
        _command = command;
        _role = role;
        _guard = guard;
        _origin = DatabasePrincipalOrigin.Find(builder);
        _password = builder.Password is { } password ? DatabasePasswordVerifier.Create(password) : null;
    }

    internal static SqlUserChange Bind(SqlQueryRequest request)
    {
        var expression = request.Statement.SqlExpression;
        var parameters = SqlQueryExecutor.NormalizeParameters(request.Parameters);
        var create = expression as SqlCreateUserExpression;
        var alter = expression as SqlAlterUserExpression;
        var drop = expression as SqlDropUserExpression;
        string name = create?.Name ?? alter?.Name ?? drop!.Name;
        DatabaseRole? role = (create?.Role ?? alter?.Role) switch
        {
            SqlUserRole.Reader => DatabaseRole.Reader,
            SqlUserRole.Writer => DatabaseRole.Writer,
            SqlUserRole.Owner => DatabaseRole.Owner,
            _ => null,
        };

        string? password = create?.Password ?? alter?.Password;
        if ((create?.PasswordParameter ?? alter?.PasswordParameter) is { } parameter)
        {
            if (parameters is null || !parameters.TryGetValue(parameter[1..], out var value) || value is not string text)
            {
                throw new SqlPlanningException("CS01020", ErrorMessages.UserPasswordMissing, expression.Location);
            }
            password = text;
        }

        try
        {
            // ALTER without ROLE keeps the current role under the writer lock. The builder
            // only needs a valid role here to validate the other parts of the statement.
            var builder = new DatabasePrincipalBuilder(name, role ?? DatabaseRole.Reader);
            if (password is not null) { builder.FromPassword(password); }
            else if (create?.Subject is { } subject) { builder.FromExternal(create.Issuer!, subject); }
            else if (create?.Group is { } group) { builder.FromExternalGroup(create.Issuer!, group); }
            return new SqlUserChange(builder, expression.CommandType, role, create?.IfNotExists ?? drop?.IfExists ?? false);
        }
        catch (ArgumentException error)
        {
            throw new SqlPlanningException("CS03091", error.Message, expression.Location);
        }
    }

    internal async Task<DatabaseResult> ExecuteAsync(DatabasePrincipalStore store, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        if (statement.ScriptReceipt is { } receipt)
        {
            throw new SqlPlanningException("CS03204", string.Format(CultureInfo.CurrentCulture, ErrorMessages.UserScript, receipt.Name));
        }
        statement.Metrics.IsPlanned = true;
        var completion = await statement.PrepareResultAsync(new SqlQueryResult(DatabaseResultStatus.Success, 0),
            cancellationToken).ConfigureAwait(false);
        var result = _command switch
        {
            SqlQueryCommandType.Create => await store.Create(new DatabasePrincipal(_name, _role!.Value, _origin, _password),
                cancellationToken).ConfigureAwait(false),
            SqlQueryCommandType.Alter => await store.Alter(_name, _role, _password, cancellationToken).ConfigureAwait(false),
            SqlQueryCommandType.Drop => await store.Drop(_name, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException(),
        };
        switch (result)
        {
            case Result.Changed:
                statement.Metrics.RecordSelfCommit();
                SqlPlanExecutor.AfterSelfCommit?.Invoke();
                return completion;
            case Result.NameTaken when _guard:
            case Result.Missing when _guard:
                return completion;
            case Result.NameTaken: throw new SqlPlanningException("CS03092", string.Format(CultureInfo.CurrentCulture, ErrorMessages.UserNameTaken, _name));
            case Result.OriginTaken: throw new SqlPlanningException("CS03093", string.Format(CultureInfo.CurrentCulture, ErrorMessages.UserOriginTaken, _name));
            case Result.Missing: throw new SqlPlanningException("CS03094", string.Format(CultureInfo.CurrentCulture, ErrorMessages.UserMissing, _name));
            case Result.Declared: throw new SqlPlanningException("CS03095", string.Format(CultureInfo.CurrentCulture, ErrorMessages.UserDeclared, _name));
            case Result.NoPassword: throw new SqlPlanningException("CS03096", string.Format(CultureInfo.CurrentCulture, ErrorMessages.UserWithoutPassword, _name));
            default: throw new InvalidOperationException();
        }
    }

    private sealed class DebugView
    {
        public DebugView(SqlUserChange change) { }
    }
}
