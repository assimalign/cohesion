using System;
using System.IO;
using System.Text;

using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis.Text;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Sdk.Database.Tasks;

/// <summary>
/// Checks the syntax of every statement in a project's SQL files.
/// </summary>
public sealed class CheckSqlFilesTask : DatabaseTask
{
    /// <summary>
    /// The SQL files included in the build.
    /// </summary>
    [Required]
    public ITaskItem[] SqlFiles { get; set; } = [];

    /// <inheritdoc />
    public override bool Execute()
    {
        var parser = new SqlQueryParser(new SqlQueryParserOptions
        {
            ExpressionNestingLimit = SqlQueryParserOptions.MaximumExpressionNestingLimit,
        });
        // A matching UTF-8 preamble keeps the strict decoder. A UTF-16 or UTF-32
        // preamble selects that encoding instead.
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
        foreach (var file in SqlFiles)
        {
            string path = file.GetMetadata("FullPath");
            string sql;
            try
            {
                sql = File.ReadAllText(path, utf8);
            }
            catch (DecoderFallbackException)
            {
                Log.LogError(null, "COHDBSDK112", null, path, 0, 0, 0, 0, ErrorMessages.SqlFileInvalidEncoding);
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.LogError(null, "COHDBSDK100", null, path, 0, 0, 0, 0, exception.Message);
                continue;
            }

            CheckStatements(path, sql, parser);
        }
        return !Log.HasLoggedErrors;
    }

    private void CheckStatements(string path, string sql, SqlQueryParser parser)
    {
        var source = SourceText.From(sql);
        SqlScriptSplitter.Split(sql, range =>
        {
            var statement = parser.Parse(sql.AsSpan()[range]);
            foreach (var diagnostic in statement.Diagnostics)
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error) { continue; }

                var position = source.Lines.GetLinePosition(range.Start.Value + (diagnostic.Start ?? 0));
                Log.LogError(null, "COHDBSDK111", null, path, position.Line + 1, position.Character + 1, 0, 0,
                    ErrorMessages.ExecuteStatementCoreAsyncFailure, diagnostic.Code, diagnostic.Message);
            }
        });
    }
}
