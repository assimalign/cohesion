using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

internal sealed class SqlCatalogComparison
{
    private const int limit = 10;
    private readonly List<string> _details = [];
    private int _missingMembers;

    internal int Differences { get; private set; }

    // A missing table gets one diagnostic. For adoption it costs as much as
    // the table and its columns, keys and indexes together.
    internal int Distance => Differences + _missingMembers;
    internal int CommonObjects { get; private set; }

    internal string Message => string.Join("\n", _details) + (Differences <= limit ? "" :
        "\n" + string.Format(CultureInfo.CurrentCulture, ErrorMessages.MoreDifferences, Differences - limit));

    // Compare the two projections of the system views. At adoption only database
    // objects that occurred somewhere in the log are relevant.
    internal static SqlCatalogComparison Compare(SqlMigrationCatalog log, SqlMigrationCatalog other,
        IReadOnlySet<string>? scope = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var result = new SqlCatalogComparison();
        foreach (var (key, left) in log.Objects)
        {
            token.ThrowIfCancellationRequested();
            if (!other.Objects.TryGetValue(key, out var right))
            {
                result._missingMembers += left.Members.Count;
                Difference(left.Label);
                continue;
            }
            result.CommonObjects++;
            if (!SameValue(left.Description, right.Description))
            {
                Difference(left.Label, left.Description, right.Description);
                continue;
            }
            HashSet<string>? paired = null;
            foreach (var (name, member) in left.Members)
            {
                token.ThrowIfCancellationRequested();
                if (!right.Members.TryGetValue(name, out var expected))
                {
                    // An unfiltered unique index appears as a constraint. A
                    // change in uniqueness must still show both definitions.
                    if (member.IndexAlias is { } alias && !left.Members.ContainsKey(alias) &&
                        right.Members.TryGetValue(alias, out var index) && index.IndexAlias is not null)
                    {
                        (paired ??= new(StringComparer.OrdinalIgnoreCase)).Add(alias);
                        string label = name.StartsWith("index ", StringComparison.Ordinal) ? name : alias;
                        Difference(left.Label + ", " + label, member.Values[0], index.Values[0]);
                        continue;
                    }
                    if (member.GeneratedName && PairConstraint(member)) { continue; }
                    if (!member.SqlOnly) { Difference(left.Label + ", " + (member.GeneratedName ? member.Values[0] : name)); }
                    continue;
                }
                for (int i = 0; i < member.Values.Length; i++)
                {
                    if (member.NonLiteralDefault && expected.Values[i] == SqlMigrationCatalog.NoDefault) { continue; }
                    if (!SameMemberValue(member, expected, i))
                    { Difference(left.Label + ", " + name, member.Values[i], expected.Values[i]); }
                }
            }
            foreach (string name in right.Members.Keys)
            {
                token.ThrowIfCancellationRequested();
                if (!left.Members.ContainsKey(name) && paired?.Contains(name) != true) { Missing(right.Label + ", " + name); }
            }

            // Reserve all name matches before considering definitions. Equal
            // unnamed CHECKs still need separate partners.
            bool PairConstraint(SqlMigrationCatalog.Member definition)
            {
                foreach (var (name, candidate) in right.Members)
                {
                    token.ThrowIfCancellationRequested();
                    if (candidate.IndexAlias is { } alias && left.Members.TryGetValue(alias, out var index) && index.IndexAlias is not null)
                    { continue; }
                    if (name.StartsWith("constraint ", StringComparison.Ordinal) && !left.Members.ContainsKey(name) &&
                        SameMemberValue(definition, candidate, 0) && (paired ??= new(StringComparer.OrdinalIgnoreCase)).Add(name))
                    { return true; }
                }
                return false;
            }
        }
        foreach (var (key, right) in other.Objects)
        {
            token.ThrowIfCancellationRequested();
            if ((scope is null || scope.Contains(key)) && !log.Objects.ContainsKey(key))
            {
                result._missingMembers += right.Members.Count;
                Missing(right.Label);
            }
        }
        return result;

        void Difference(string subject, string? left = null, string? right = null)
        {
            if (++result.Differences > limit) { return; }
            string format = left is null ? ErrorMessages.LogOnly :
                scope is null ? ErrorMessages.SchemaDifference : ErrorMessages.DatabaseDifference;
            result._details.Add(string.Format(CultureInfo.CurrentCulture, format, subject, left, right));
        }

        void Missing(string subject)
        {
            if (++result.Differences > limit) { return; }
            result._details.Add(string.Format(CultureInfo.CurrentCulture,
                scope is null ? ErrorMessages.SchemaOnly : ErrorMessages.DatabaseOnly, subject));
        }
    }

    private static bool SameMemberValue(SqlMigrationCatalog.Member left, SqlMigrationCatalog.Member right, int index)
    {
        // An unrelated table can make a target ambiguous on just one side.
        // Use the name in that case only. Two resolved references must agree.
        if (left.ByKeyName is { } leftName && right.ByKeyName is null && SameValue(leftName, right.Values[index])) { return true; }
        if (right.ByKeyName is { } rightName && left.ByKeyName is null && SameValue(left.Values[index], rightName)) { return true; }
        return SameValue(left.Values[index], right.Values[index]);
    }

    internal static bool SameValue(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (left.Length != right.Length) { return false; }
        char delimiter = '\0';
        while (!left.IsEmpty)
        {
            int quote = delimiter == '\0' ? left.IndexOfAny('\'', '"') : left.IndexOf(delimiter);
            int length = quote < 0 ? left.Length : quote + 1;
            if (!left[..length].Equals(right[..length], delimiter == '\'' ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            { return false; }
            // Doubled delimiters close and immediately reopen the same quoted span.
            // An apostrophe inside a quoted identifier never starts a literal.
            if (quote < 0) { break; }
            delimiter = delimiter == '\0' ? left[quote] : '\0';
            left = left[length..];
            right = right[length..];
        }
        return true;
    }
}
