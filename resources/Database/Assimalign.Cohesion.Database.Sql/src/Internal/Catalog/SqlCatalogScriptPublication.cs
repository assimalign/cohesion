using System;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The expected statement target and preceding state for one atomic script publication.
/// </summary>
internal sealed class SqlCatalogScriptPublication
{
    // Under the writer monitor, match both the generation and the exact preceding receipt.
    // Targets use T:"schema"."table", I:"schema"."table"."index", F:"name"(storage types)
    // or D:"name". Double embedded quotes and compare identifiers without case.
    // Non-DDL statements have an empty target.
    public SqlCatalogScriptPublication(
        string name,
        string contentHash,
        int statementCount,
        SqlCatalogScript? previous,
        ulong expectedGeneration,
        string expectedObject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentNullException.ThrowIfNull(expectedObject);
        if (contentHash.Length != 64 || !contentHash.All(Uri.IsHexDigit) || statementCount <= 0 ||
            expectedObject.Length != 0 && string.IsNullOrWhiteSpace(expectedObject))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogScriptPublicationArgument);
        }
        Name = name;
        ContentHash = contentHash;
        StatementCount = statementCount;
        Previous = previous;
        ExpectedGeneration = expectedGeneration;
        ExpectedObject = expectedObject;
    }

    // A stable, case-sensitive script name.
    public string Name { get; }
    // The SHA-256 digest of the exact UTF-8 script body.
    public string ContentHash { get; }
    public int StatementCount { get; }
    // The exact expected preceding receipt, or null before the script starts.
    public SqlCatalogScript? Previous { get; }
    public ulong ExpectedGeneration { get; }
    // The expected mutation target; an empty string identifies a non-DDL statement.
    public string ExpectedObject { get; }
    // The prefix that successful publication completes.
    public int CompletedStatements => (Previous?.CompletedStatements ?? 0) + 1;
    // The catalog generation before this script began.
    public ulong BaseGeneration => Previous?.BaseGeneration ?? ExpectedGeneration;
}
