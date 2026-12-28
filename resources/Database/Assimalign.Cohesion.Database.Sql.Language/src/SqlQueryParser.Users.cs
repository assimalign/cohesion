using Assimalign.Cohesion.Database.Execution.Internal;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private bool _userStatement;

    private SqlQueryExpression ParseUser(ref TokenLexer lexer, int start, SqlQueryCommandType command)
    {
        _userStatement = true;
        bool create = command == SqlQueryCommandType.Create;
        bool drop = command == SqlQueryCommandType.Drop;
        RequireSchemaClause(ref lexer, create ? SqlClauses.CreateUser : drop ? SqlClauses.DropUser : SqlClauses.AlterUser);
        Advance(ref lexer);
        bool guard = (create || drop) && ParseExistenceGuard(ref lexer, notExists: create);
        string name = ParseDefinitionName(ref lexer, "user name");
        if (drop)
        {
            return new SqlDropUserExpression(name, guard, Location.Create(1, 1, start, _lastTokenEnd));
        }

        string? password = null;
        string? parameter = null;
        string? issuer = null;
        string? subject = null;
        string? group = null;
        if (IsWord(ref lexer, "WITH"))
        {
            Advance(ref lexer);
            ExpectWord(ref lexer, "PASSWORD");
            if (lexer.Current.Type == TokenType.String)
            {
                password = CurrentStringValue(ref lexer);
                Advance(ref lexer);
            }
            else if (lexer.Current.Type == TokenType.Parameter && lexer.Current.Value[0] == '@'
                && ParameterBindings.IsValidReference(CurrentText(ref lexer)))
            {
                parameter = CurrentText(ref lexer);
                Advance(ref lexer);
            }
            else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.UserPasswordExpected); }
        }
        else if (create)
        {
            ExpectWord(ref lexer, "FROM");
            ExpectWord(ref lexer, "EXTERNAL");
            ExpectWord(ref lexer, "PROVIDER");
            ExpectWord(ref lexer, "ISSUER");
            issuer = ParseOriginText(ref lexer);
            bool isGroup = IsWord(ref lexer, "GROUP");
            if (isGroup || IsWord(ref lexer, "SUBJECT")) { Advance(ref lexer); }
            else { AddExpectedDiagnostic(ref lexer, "SUBJECT or GROUP"); }
            if (isGroup) { group = ParseOriginText(ref lexer); }
            else { subject = ParseOriginText(ref lexer); }
        }

        SqlUserRole? role = null;
        if (create || password is null && parameter is null || IsWord(ref lexer, "ROLE"))
        {
            ExpectWord(ref lexer, "ROLE");
            if (IsWord(ref lexer, "READER")) { role = SqlUserRole.Reader; }
            else if (IsWord(ref lexer, "WRITER")) { role = SqlUserRole.Writer; }
            else if (IsWord(ref lexer, "OWNER")) { role = SqlUserRole.Owner; }
            else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.UserRoleExpected); }
            if (role.HasValue) { Advance(ref lexer); }
        }

        var location = Location.Create(1, 1, start, _lastTokenEnd);
        return create
            ? new SqlCreateUserExpression(name, guard, password, parameter, issuer, subject, group, role.GetValueOrDefault(), location)
            : new SqlAlterUserExpression(name, password, parameter, role, location);
    }

    private string ParseOriginText(ref TokenLexer lexer)
    {
        if (lexer.Current.Type != TokenType.String)
        {
            AddSyntaxDiagnostic(ref lexer, ErrorMessages.UserOriginExpected);
            return string.Empty;
        }
        string text = CurrentStringValue(ref lexer);
        Advance(ref lexer);
        return text;
    }
}
