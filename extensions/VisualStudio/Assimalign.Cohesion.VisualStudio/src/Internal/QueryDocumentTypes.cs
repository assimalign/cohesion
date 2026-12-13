using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;

namespace Assimalign.Cohesion.VisualStudio.Internal;

internal static class QueryDocumentTypes
{
    internal const string FileNamePattern = @"(?i)\.(csql|coql|cgql)$";

    [VisualStudioContribution]
    internal static DocumentTypeConfiguration Sql => new("Cohesion.SQL")
    {
        FileExtensions = [".csql"],
        BaseDocumentType = DocumentType.KnownValues.Code
    };

    [VisualStudioContribution]
    internal static DocumentTypeConfiguration Oql => new("Cohesion.OQL")
    {
        FileExtensions = [".coql"],
        BaseDocumentType = DocumentType.KnownValues.Code
    };

    [VisualStudioContribution]
    internal static DocumentTypeConfiguration Gql => new("Cohesion.GQL")
    {
        FileExtensions = [".cgql"],
        BaseDocumentType = DocumentType.KnownValues.Code
    };

    internal static string Extension(string language)
        => language is "sql" or "oql" or "gql" ? ".c" + language : ".txt";
}
