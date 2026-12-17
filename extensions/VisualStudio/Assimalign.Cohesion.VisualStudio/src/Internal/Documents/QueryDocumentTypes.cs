using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.Extensibility.LanguageServer;

namespace Assimalign.Cohesion.VisualStudio.Internal;

#pragma warning disable VSEXTPREVIEW_LSP // The base type is part of the VS 18.11 LSP provider API.
internal static class QueryDocumentTypes
{
    internal const string FileNamePattern = @"(?i)\.(csql|coql|cgql|chttp)$";

    [VisualStudioContribution]
    internal static DocumentTypeConfiguration Sql => new("Cohesion.SQL")
    {
        FileExtensions = [".csql"],
        BaseDocumentType = LanguageServerProvider.LanguageServerBaseDocumentType
    };

    [VisualStudioContribution]
    internal static DocumentTypeConfiguration Oql => new("Cohesion.OQL")
    {
        FileExtensions = [".coql"],
        BaseDocumentType = LanguageServerProvider.LanguageServerBaseDocumentType
    };

    [VisualStudioContribution]
    internal static DocumentTypeConfiguration Gql => new("Cohesion.GQL")
    {
        FileExtensions = [".cgql"],
        BaseDocumentType = LanguageServerProvider.LanguageServerBaseDocumentType
    };

    [VisualStudioContribution]
    internal static DocumentTypeConfiguration Http => new("Cohesion.HTTP")
    {
        FileExtensions = [".chttp"],
        BaseDocumentType = LanguageServerProvider.LanguageServerBaseDocumentType
    };

    internal static string Extension(string language)
        => language is "sql" or "oql" or "gql" or "http" ? ".c" + language : ".txt";
}
#pragma warning restore VSEXTPREVIEW_LSP
