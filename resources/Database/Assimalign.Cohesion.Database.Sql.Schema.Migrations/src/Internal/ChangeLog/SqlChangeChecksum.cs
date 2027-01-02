using System;
using System.Security.Cryptography;
using System.Text;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Computes the checksum that says whether a recorded change set was edited.
/// </summary>
internal static class SqlChangeChecksum
{
    internal const string Version = "1:";

    // Copy the original text. Splitting a token into touching tokens or recognizing a new
    // keyword must not change an old checksum. Leave one space for each internal gap.
    internal static string Compute(string sql)
    {
        var text = new StringBuilder();
        int end = 0, length = 0;
        foreach (var token in new TokenLexer(sql, SqlLanguageProfile.Instance.ToLexerOptions()))
        {
            if (token.Type == TokenType.Comment) { continue; }
            if (end != 0 && token.Position > end) { text.Append(' '); }
            text.Append(sql, token.Position, token.Value.Length);
            end = token.Position + token.Value.Length;
            if (token.Type != TokenType.Semicolon) { length = text.Length; }
        }
        byte[] bytes = Encoding.UTF8.GetBytes(text.ToString(0, length));
        return Version + Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
