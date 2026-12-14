using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Host.Tests;

internal sealed class ClassifyingLanguageTool : FakeLanguageTool, ILanguageTool
{
    public ValueTask<IReadOnlyList<LanguageToken>> ClassifyAsync(LanguageDocument document,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<LanguageToken>>(document.TargetNodeId.HasValue
            ? [new(0, document.Text.Length, LanguageTokenKind.Type)]
            : [new(0, 3, LanguageTokenKind.Keyword), new(4, document.Text.Length - 4, LanguageTokenKind.Comment)]);
}
