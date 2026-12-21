using System;

namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

/// <summary>
/// The SQL recognized-unsupported table (#1101): every word or operator outside the profile's
/// keyword list that the parser recognizes as an unsupported construct and rejects with
/// <c>CK00001</c>, plus the clause keywords the preflight scan matches through this table,
/// each with the construct its diagnostic names.
/// </summary>
/// <remarks>
/// <para>
/// Profile keywords that start an unsupported construct by another rule, such as <c>LEFT</c> or
/// <c>CROSS</c>, have no entry; the keyword-disposition corpus covers them through the profile.
/// Non-executing window function names have call-position entries (#1103).
/// Niladic datetime names execute and are recognized separately (#1120).
/// </para>
/// <para>
/// The preflight clause scan matches the <see cref="SqlWordPosition.Clause"/> entries wherever
/// the lexer reports them as keywords. The other entries are matched by the rule their
/// position names, at the parser branch that recognizes the construct. An item that adds an
/// entry adds its case to the keyword-disposition corpus in the same change, or
/// <c>SqlKeywordDispositionTests</c> fails. The corpus also checks that each entry's diagnostic
/// names the entry's construct.
/// </para>
/// </remarks>
internal static class SqlUnsupportedVocabulary
{
    /// <summary>The table, in the order the dialect documents it.</summary>
    internal static readonly SqlUnsupportedWord[] Words =
    [
        new("RECURSIVE", SqlClauses.Recursive, SqlWordPosition.Clause),
        new("MATERIALIZED", "[NOT] MATERIALIZED", SqlWordPosition.Rule),
        new("SEARCH", "SEARCH/CYCLE", SqlWordPosition.Rule),
        new("FOR", "FOR NO KEY UPDATE / FOR KEY SHARE", SqlWordPosition.Rule),
        new("WINDOW", SqlClauses.Window, SqlWordPosition.Clause),
        new("PERCENT", "PERCENT", SqlWordPosition.Rule),
        new("TIES", "WITH TIES", SqlWordPosition.Rule),
        new("OVER", SqlClauses.Over, SqlWordPosition.Clause),
        new("PARTITION", SqlClauses.Partition, SqlWordPosition.Clause),
        new("USING", SqlClauses.Using, SqlWordPosition.Clause),
        new("COLLATION", "user-defined collations (CREATE COLLATION)", SqlWordPosition.Rule),
        new("FULLTEXT", "collation-aware full-text indexes", SqlWordPosition.Rule),
        new("WITHIN", "WITHIN GROUP", SqlWordPosition.Rule),
    ];

    /// <summary>Whether a name is a recognized function that does not execute.</summary>
    internal static bool IsFunction(string name)
    {
        foreach (var word in Words)
        {
            if (word.Position is SqlWordPosition.Function or SqlWordPosition.NiladicFunction or SqlWordPosition.WindowFunction &&
                name.Equals(word.Spelling, StringComparison.OrdinalIgnoreCase))
            { return true; }
        }
        return false;
    }

    /// <summary>Whether a name is a window function awaiting execution.</summary>
    internal static bool IsWindowFunction(ReadOnlySpan<char> name)
    {
        foreach (var word in Words)
        {
            if (word.Position == SqlWordPosition.WindowFunction &&
                name.Equals(word.Spelling, StringComparison.OrdinalIgnoreCase))
            { return true; }
        }
        return false;
    }

    /// <summary>Whether a name has the ISO niladic datetime spelling.</summary>
    internal static bool IsNiladicFunction(string name) =>
        name.Equals("CURRENT_DATE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("CURRENT_TIME", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("LOCALTIME", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("LOCALTIMESTAMP", StringComparison.OrdinalIgnoreCase);

    /// <summary>Finds the clause a <see cref="SqlWordPosition.Clause"/> keyword names.</summary>
    /// <param name="keyword">The keyword as written.</param>
    /// <param name="clause">The clause name, when the keyword is a clause entry.</param>
    /// <returns><see langword="true"/> when the keyword is a clause entry.</returns>
    internal static bool TryGetClause(ReadOnlySpan<char> keyword, out string clause)
    {
        foreach (var word in Words)
        {
            if (word.Position == SqlWordPosition.Clause &&
                keyword.Equals(word.Spelling, StringComparison.OrdinalIgnoreCase))
            {
                clause = word.Construct;
                return true;
            }
        }

        clause = string.Empty;
        return false;
    }
}
