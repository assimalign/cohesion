using System;

using Assimalign.Cohesion.Database.Language;

// Deviates from the repo RootNamespace rule per shared-source design: the engine and Database SDK use the same script boundaries.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

internal static class SqlScriptSplitter
{
    // Keep each statement's original offset and leading trivia. Only a semicolon token
    // ends a statement, so quoted text and comments can contain semicolons.
    internal static void Split(string sql, Action<Range> visit)
    {
        int start = 0;
        bool content = false;
        foreach (var token in new TokenLexer(sql, SqlLanguageProfile.Instance.ToLexerOptions()))
        {
            if (token.Type == TokenType.Semicolon)
            {
                if (content) { visit(start..token.Position); }
                start = token.Position + 1;
                content = false;
            }
            else if (token.Type != TokenType.Comment) { content = true; }
        }
        if (content) { visit(start..sql.Length); }
    }
}
