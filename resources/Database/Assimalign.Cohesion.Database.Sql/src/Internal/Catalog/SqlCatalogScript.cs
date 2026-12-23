using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// An immutable, forward-only declared-script receipt read from durable catalog state.
/// </summary>
internal sealed record SqlCatalogScript
{
    // Each completed statement has one target and one parameter vector. A missing
    // parameter list supplies empty vectors. DROP FUNCTION preserves the requested
    // types resolved to the removed signature.
    public SqlCatalogScript(
        string name,
        string contentHash,
        int statementCount,
        int completedStatements,
        ulong baseGeneration,
        ulong generation,
        IReadOnlyList<string>? objects = null,
        IReadOnlyList<string>? statementObjects = null,
        IReadOnlyList<IReadOnlyList<string>>? statementParameterTypes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        if (contentHash.Length != 64 || !System.Linq.Enumerable.All(contentHash, Uri.IsHexDigit) ||
            statementCount < 0 || completedStatements < 0 || completedStatements > statementCount || generation < baseGeneration)
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogScriptArgument);
        }
        Name = name;
        ContentHash = contentHash;
        StatementCount = statementCount;
        CompletedStatements = completedStatements;
        BaseGeneration = baseGeneration;
        Generation = generation;
        Objects = Array.AsReadOnly(objects?.ToArray() ?? []);
        StatementObjects = Array.AsReadOnly(statementObjects?.ToArray() ?? []);
        if (StatementObjects.Count != completedStatements || StatementObjects.Any(value => value is null) ||
            Objects.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogScriptArgument2);
        }
        if (statementParameterTypes is not null && (statementParameterTypes.Count != completedStatements ||
            statementParameterTypes.Any(types => types is null || types.Any(string.IsNullOrWhiteSpace))))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogScriptArgument3);
        }
        StatementParameterTypes = Array.AsReadOnly(statementParameterTypes is null
            ? Enumerable.Range(0, completedStatements).Select(_ => (IReadOnlyList<string>)Array.Empty<string>()).ToArray()
            : statementParameterTypes.Select(types => (IReadOnlyList<string>)Array.AsReadOnly(types.ToArray())).ToArray());
    }
    // The script-owned table and index identities.
    public IReadOnlyList<string> Objects { get; }
    // The ordered catalog-derived target of each completed statement; non-DDL statements have an empty target.
    public IReadOnlyList<string> StatementObjects { get; }
    // The created definition's parameter types or the drop's requested types resolved by SQL; other statements have an empty vector.
    public IReadOnlyList<IReadOnlyList<string>> StatementParameterTypes { get; }
    // The stable, case-sensitive name.
    public string Name { get; }
    // The SHA-256 digest of the exact UTF-8 script body.
    public string ContentHash { get; }
    public int StatementCount { get; }
    // The durably committed statement prefix.
    public int CompletedStatements { get; }
    // The generation before the script began.
    public ulong BaseGeneration { get; }
    // The last generation committed by the script.
    public ulong Generation { get; }
}
