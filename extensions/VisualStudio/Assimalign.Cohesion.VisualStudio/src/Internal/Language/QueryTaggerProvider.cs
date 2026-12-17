using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[VisualStudioContribution]
internal sealed class QueryTaggerProvider : TextViewTaggerProvider<ClassificationTag, QueryTagger>
{
    public QueryTaggerProvider(ShellSession session) => Session = session;

    internal ShellSession Session { get; }

    public override TextViewExtensionConfiguration TextViewExtensionConfiguration => new()
    {
        AppliesTo = [DocumentFilter.FromDocumentType(QueryDocumentTypes.Sql),
            DocumentFilter.FromDocumentType(QueryDocumentTypes.Oql),
            DocumentFilter.FromDocumentType(QueryDocumentTypes.Gql),
            DocumentFilter.FromDocumentType(QueryDocumentTypes.Http)]
    };
}
