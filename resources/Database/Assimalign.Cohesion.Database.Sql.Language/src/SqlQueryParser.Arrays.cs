using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private SqlExpression ParseArraySubscripts(ref TokenLexer lexer, SqlExpression operand, bool assignment = false)
    {
        bool first = true;
        while (!NestingExceeded && lexer.Current.Type == TokenType.LeftBracket)
        {
            int start = lexer.Current.Position;
            if (first && assignment) { RequireSkippedConstruct(start, start + 1, "subscript assignment"); }
            else if (!first && !assignment) { RequireSkippedConstruct(start, start + 1, "multidimensional array subscript"); }
            Advance(ref lexer);
            var bound = lexer.Current.Type == TokenType.Colon ? null : ParseOperand(ref lexer, OperandRule.Expression);
            bool slice = lexer.Current.Type == TokenType.Colon;
            SqlExpression? upper = bound;
            if (slice)
            {
                Advance(ref lexer);
                upper = lexer.Current.Type == TokenType.RightBracket ? null : ParseOperand(ref lexer, OperandRule.Expression);
            }
            Expect(ref lexer, TokenType.RightBracket, ErrorMessages.ArraySubscriptClosingExpected);
            if (first && !assignment)
            {
                operand = Nest(ref lexer, new SqlArraySubscriptExpression(operand, slice ? bound : null, upper, slice,
                    Location.Create(1, 1, start, _lastTokenEnd)));
            }
            first = false;
        }
        return operand;
    }
}
