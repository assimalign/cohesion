using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Host.Tests;

internal class FakeLanguageTool : FakeTool, ILanguageTool
{
    public override IReadOnlyList<QueryLanguage> Languages { get; } =
        [new("sql", "SQL", "Sql"), new("gql", "GQL", "Graph"), new("oql", "OQL", "Documents")];

    public virtual ValueTask<IReadOnlyList<LanguageToken>> ClassifyAsync(LanguageDocument document,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<LanguageToken>>([]);

    public ValueTask<IReadOnlyList<LanguageDiagnostic>> AnalyzeAsync(LanguageDocument document,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<LanguageDiagnostic>>(document.Text == "ok" ? [] :
            [new(new TextRange(document.Text.Length - 1, document.Text.Length), ToolMessageSeverity.Error, document.Text, "TEST")]);

    public async ValueTask<LanguageCompletionList> CompleteAsync(LanguageDocument document, int offset,
        CancellationToken cancellationToken = default)
    {
        if (document.Text == "slow")
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        if (document.Text == "fail")
        {
            throw new InvalidOperationException();
        }
        return new([new(document.Language, LanguageCompletionKind.Field, document.TargetNodeId?.Value, $"item{offset}")], true);
    }

    public ValueTask<LanguageHover?> HoverAsync(LanguageDocument document, int offset,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<LanguageHover?>(new(new TextRange(offset - 1, offset), "**column**"));
}
