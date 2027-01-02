using System;
using System.IO;
using System.Text;

using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis.Text;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Sdk.Database.Tasks;

/// <summary>
/// Checks the syntax of every statement in a project's SQL, OQL and GQL files.
/// </summary>
public sealed class CheckQueryFilesTask : DatabaseTask
{
    /// <summary>
    /// The query files included in the build. Each physical file extension selects its parser.
    /// </summary>
    [Required]
    public ITaskItem[] QueryFiles { get; set; } = [];

    /// <inheritdoc />
    public override bool Execute()
    {
        Language? sql = null, oql = null, gql = null;
        // A matching UTF-8 preamble keeps the strict decoder. A UTF-16 or UTF-32
        // preamble selects that encoding instead.
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
        foreach (var file in QueryFiles)
        {
            string path = file.GetMetadata("FullPath");
            var language = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".csql" => sql ??= CreateSql(),
                ".coql" => oql ??= CreateOql(),
                ".cgql" => gql ??= CreateGql(),
                _ => null,
            };
            if (language is null)
            {
                Log.LogError(null, "COHDBSDK113", null, path, 0, 0, 0, 0, ErrorMessages.QueryFileInvalidExtension);
                continue;
            }

            string text;
            try
            {
                text = File.ReadAllText(path, utf8);
            }
            catch (DecoderFallbackException)
            {
                Log.LogError(null, "COHDBSDK112", null, path, 0, 0, 0, 0, ErrorMessages.QueryFileInvalidEncoding);
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.LogError(null, "COHDBSDK100", null, path, 0, 0, 0, 0, exception.Message);
                continue;
            }

            CheckStatements(path, text, language);
        }
        return !Log.HasLoggedErrors;
    }

    private sealed record Language(QueryLanguageProfile Profile, QueryParser Parser);

    private static Language CreateSql() => new(SqlLanguageProfile.Instance, new SqlQueryParser(new SqlQueryParserOptions
    {
        ExpressionNestingLimit = SqlQueryParserOptions.MaximumExpressionNestingLimit,
    }));

    private static Language CreateOql() => new(OqlLanguageProfile.Instance, new OqlQueryParser(allowUnregisteredFunctions: true));

    private static Language CreateGql() => new(GqlLanguageProfile.Instance, new GqlQueryParser(allowCustomFunctions: true));

    private void CheckStatements(string path, string text, Language language)
    {
        var source = SourceText.From(text);
        if (language.Profile.Language == "SQL")
        {
            SqlScriptSplitter.Split(text, Check);
            return;
        }

        // The editors keep the terminator in OQL and GQL. The GQL profile recognizes
        // the left arrow so the dashes in "<--" cannot hide the next statement.
        int start = 0;
        bool content = false;
        foreach (var token in new TokenLexer(text, language.Profile.ToLexerOptions()))
        {
            if (token.Type == TokenType.Semicolon)
            {
                int end = token.Position + token.Value.Length;
                if (content) { CheckSegment(end); }
                start = end;
                content = false;
            }
            else if (token.Type != TokenType.Comment) { content = true; }
        }
        if (content) { CheckSegment(text.Length); }

        void CheckSegment(int end)
        {
            var segment = text.AsSpan(start, end - start).TrimStart();
            int offset = end - segment.Length;
            Check(offset..(offset + segment.TrimEnd().Length));
        }

        void Check(Range range)
        {
            var statement = language.Parser.Parse(text.AsSpan()[range]);
            foreach (var diagnostic in statement.Diagnostics)
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error) { continue; }

                var position = source.Lines.GetLinePosition(range.Start.Value + (diagnostic.Start ?? 0));
                Log.LogError(null, "COHDBSDK111", null, path, position.Line + 1, position.Character + 1, 0, 0,
                    ErrorMessages.QueryFileParseError, language.Profile.Language, diagnostic.Code, diagnostic.Message);
            }
        }
    }
}
