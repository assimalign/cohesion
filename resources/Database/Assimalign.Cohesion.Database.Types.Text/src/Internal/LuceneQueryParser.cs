using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

internal static class LuceneQueryParser
{
    // Classic boolean clauses are collected per parenthesized group. An AND can
    // promote its preceding clause, so commit that clause only once the next join is known.
    private enum Occurrence { Optional, Required, Prohibited }

    private sealed class Group
    {
        internal TextQueryNode? Required;
        internal TextQueryNode? Optional;
        internal TextQueryNode? Prohibited;
        internal TextQueryNode? Last;
        internal Occurrence LastOccurrence;
        internal Occurrence Modifier;
        internal bool Conjunction;
        internal bool HasClause;
        internal bool NeedsClause;

        private void Commit()
        {
            if (Last is null) { return; }
            if (LastOccurrence == Occurrence.Prohibited) { Prohibited = Join(TextQueryKind.Or, Prohibited, Last); }
            else if (LastOccurrence == Occurrence.Required) { Required = Join(TextQueryKind.And, Required, Last); }
            else { Optional = Join(TextQueryKind.Or, Optional, Last); }
            Last = null;
        }

        internal void Add(TextQueryNode node)
        {
            // Classic addClause promotes the last surviving clause, even when
            // the current analyzer output is empty (e.g. an English stop word).
            if (Conjunction && LastOccurrence == Occurrence.Optional) { LastOccurrence = Occurrence.Required; }
            if (node.Kind != TextQueryKind.Empty)
            {
                Commit();
                Last = node;
                LastOccurrence = Modifier == Occurrence.Optional && Conjunction ? Occurrence.Required : Modifier;
            }
            Modifier = Occurrence.Optional;
            HasClause = true;
            NeedsClause = Conjunction = false;
        }

        internal TextQueryNode Finish()
        {
            Commit();
            TextQueryNode? eligible = Required ?? Optional;
            if (eligible is null) { return TextQueryNode.Empty; }
            if (Prohibited is not null)
            {
                eligible = TextQueryNode.Create(TextQueryKind.And, eligible, TextQueryNode.Create(TextQueryKind.Not, Prohibited));
            }
            return Required is not null && Optional is not null
                ? TextQueryNode.Create(TextQueryKind.Optional, eligible, Optional) : eligible;
        }

        private static TextQueryNode Join(TextQueryKind kind, TextQueryNode? prior, TextQueryNode current)
            => prior is null ? current : TextQueryNode.Create(kind, prior, current);
    }

    internal static TextQueryNode Parse(TextAnalyzer analyzer, string text)
    {
        var parents = new Stack<Group>();
        var group = new Group();
        int offset = 0;
        while (offset < text.Length)
        {
            int start = offset;
            char c = text[offset++];
            if (char.IsWhiteSpace(c)) { continue; }
            if (c == '(')
            {
                if (parents.Count == TextQuery.MaxNesting) { throw TextException.TooDeep(start); }
                parents.Push(group);
                group = new Group();
                continue;
            }
            if (c == ')')
            {
                if (parents.Count == 0 || group.NeedsClause || !group.HasClause) { throw TextException.Syntax(start); }
                TextQueryNode nested = group.Finish();
                group = parents.Pop();
                group.Add(nested);
                continue;
            }

            if (c is '+' or '-' or '!')
            {
                SetModifier(group, c == '+' ? Occurrence.Required : Occurrence.Prohibited, start);
                continue;
            }
            if (c is '&' or '|' && offset < text.Length && text[offset] == c)
            {
                offset++;
                SetJoin(group, c == '&', start);
                continue;
            }
            bool quoted = c == '"';
            offset = quoted ? offset : start;
            var term = new StringBuilder();
            bool escaped = false, prefix = false, closed = false;
            while (offset < text.Length)
            {
                c = text[offset];
                if (c == '\\')
                {
                    int escape = offset++;
                    if (offset == text.Length) { throw TextException.Syntax(escape); }
                    escaped = true;
                    if (text[offset] == 'u')
                    {
                        // Classic query strings accept a UTF-16 code unit written as four hex digits.
                        if (text.Length - offset < 5 || !ushort.TryParse(text.AsSpan(offset + 1, 4),
                            NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort codeUnit))
                        {
                            throw TextException.Syntax(escape);
                        }
                        term.Append((char)codeUnit);
                        offset += 5;
                    }
                    else { term.Append(text[offset++]); }
                    continue;
                }
                if (quoted)
                {
                    offset++;
                    if (c == '"') { closed = true; break; }
                    term.Append(c);
                    continue;
                }
                if (Boundary(text, offset)) { break; }
                if (c == '*')
                {
                    if (term.Length == 0 || (offset + 1 < text.Length && !Boundary(text, offset + 1)))
                    {
                        throw TextException.Unsupported("wildcard *", offset);
                    }
                    prefix = true;
                    offset++;
                    break;
                }
                string? unsupported = c switch
                {
                    ':' => "field selector", '~' => "fuzzy term", '^' => "boost", '[' or ']' or '{' or '}' => "range",
                    '/' => "regular expression", '?' => "wildcard ?", '<' or '>' or '=' => "comparison",
                    '&' or '|' => "single Boolean symbol", _ => null
                };
                if (unsupported is not null) { throw TextException.Unsupported(unsupported, offset); }
                term.Append(c);
                offset++;
            }
            if (quoted && !closed) { throw TextException.Syntax(start); }
            if (quoted && offset < text.Length && text[offset] == '~') { throw TextException.Unsupported("phrase proximity", offset); }
            if (quoted && offset < text.Length && text[offset] == '*') { throw TextException.Unsupported("phrase wildcard", offset); }
            string value = term.ToString();
            if (!quoted && !escaped && !prefix)
            {
                if (value is "AND" or "OR") { SetJoin(group, value == "AND", start); continue; }
                if (value == "NOT") { SetModifier(group, Occurrence.Prohibited, start); continue; }
            }
            TextQueryNode node = TextQueryParser.Document(analyzer, value, quoted ? TextQueryKind.Phrase : TextQueryKind.Or);
            if (prefix && node.Kind != TextQueryKind.Empty) { node = PrefixLast(node); }
            group.Add(node);
        }
        if (parents.Count != 0 || group.NeedsClause) { throw TextException.Syntax(offset); }
        return group.Finish();
    }

    private static bool Boundary(string text, int offset)
    {
        char c = text[offset];
        return char.IsWhiteSpace(c) || c is '(' or ')' or '"' or '!'
            || (c is '&' or '|' && offset + 1 < text.Length && text[offset + 1] == c);
    }

    private static void SetModifier(Group group, Occurrence occurrence, int offset)
    {
        if (group.Modifier != Occurrence.Optional) { throw TextException.Syntax(offset); }
        group.Modifier = occurrence;
        group.NeedsClause = true;
    }

    private static void SetJoin(Group group, bool conjunction, int offset)
    {
        if (!group.HasClause || group.NeedsClause) { throw TextException.Syntax(offset); }
        group.Conjunction = conjunction;
        group.NeedsClause = true;
    }

    private static TextQueryNode PrefixLast(TextQueryNode node)
    {
        var path = new Stack<TextQueryNode>();
        while (node.Right is not null) { path.Push(node); node = node.Right; }
        node = TextQueryNode.Create(node.Text!, node.Weights, true);
        while (path.TryPop(out TextQueryNode? parent))
        {
            node = parent.Kind == TextQueryKind.Phrase
                ? TextQueryNode.PhraseAfterCleanup(parent.Left!, node, parent.Distance)
                : TextQueryNode.Create(parent.Kind, parent.Left!, node);
        }
        return node;
    }
}
