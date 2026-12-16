using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Read field restrictions before choosing an analyzer. Operators belong to the
// query string, so the OQL lexer never sees a prefix, a sign or a phrase.
[DebuggerDisplay("DocumentSearchQuery")]
[DebuggerTypeProxy(typeof(DocumentSearchQuery.DebugView))]
internal sealed class DocumentSearchQuery
{
    private readonly string _text;
    private readonly OqlExpression _argument;
    private readonly CancellationToken _token;

    internal DocumentSearchQuery(string text, OqlExpression argument, CancellationToken token)
    {
        _text = text;
        _argument = argument;
        _token = token;
    }

    internal readonly record struct Clause(string? Path, string Value, bool Phrase, bool Prefix, bool Excluded,
        bool Alternative, int Start);

    internal List<Clause> Parse(string? defaultPath)
    {
        List<Clause> clauses = [];
        int cursor = 0;
        bool alternative = false, positive = false;
        while (cursor < _text.Length)
        {
            _token.ThrowIfCancellationRequested();
            if (char.IsWhiteSpace(_text[cursor])) { cursor++; continue; }
            int start = cursor;
            if (_text.AsSpan(cursor).StartsWith("OR", StringComparison.Ordinal) &&
                (cursor + 2 == _text.Length || char.IsWhiteSpace(_text[cursor + 2])))
            {
                if (!positive) { throw Invalid(start, ErrorMessages.SearchPositive); }
                alternative = true;
                positive = false;
                cursor += 2;
                continue;
            }
            bool excluded = _text[cursor] == '-';
            if (excluded || _text[cursor] == '+') { cursor++; }
            string? path = defaultPath;
            int field = cursor;
            bool quoted = false, invalidField = false;
            while (cursor < _text.Length)
            {
                char character = _text[cursor];
                if (quoted)
                {
                    if (character == '\'')
                    {
                        if (cursor + 1 < _text.Length && _text[cursor + 1] == '\'') { cursor++; }
                        else { quoted = false; }
                    }
                }
                else if (character == '[' && cursor + 1 < _text.Length && _text[cursor + 1] == '\'')
                { quoted = true; cursor++; }
                else if (char.IsWhiteSpace(character) || character is '"' or ':') { break; }
                else if (character is '*' or '+' or '-' or '?' or '\\') { invalidField = true; }
                cursor++;
            }
            if (cursor < _text.Length && _text[cursor] == ':')
            {
                path = _text[field..cursor++];
                if (path.Length == 0 || invalidField) { throw Invalid(field, ErrorMessages.SearchOperator); }
                try { DocumentIndexKeys.ValidatePath(path); }
                catch (ArgumentException) { throw Invalid(field, ErrorMessages.SearchOperator); }
            }
            else { cursor = field; }

            bool phrase = cursor < _text.Length && _text[cursor] == '"';
            bool prefix = false;
            string value;
            if (phrase)
            {
                int open = cursor++;
                int end = _text.IndexOf('"', cursor);
                if (end < 0) { throw Invalid(open, ErrorMessages.SearchPhrase); }
                value = _text[cursor..end];
                cursor = end + 1;
            }
            else
            {
                int first = cursor;
                while (cursor < _text.Length && !char.IsWhiteSpace(_text[cursor]))
                {
                    char c = _text[cursor];
                    if (c == '*') { prefix = true; cursor++; break; }
                    if ("\"+-:=&^|><!?(){}[]\\/~".Contains(c)) { throw Invalid(cursor, ErrorMessages.SearchOperator); }
                    cursor++;
                }
                value = _text[first..(prefix ? cursor - 1 : cursor)];
            }
            if (string.IsNullOrWhiteSpace(value)) { throw Invalid(start, ErrorMessages.SearchTermExpected); }
            if (cursor < _text.Length && !char.IsWhiteSpace(_text[cursor])) { throw Invalid(cursor, ErrorMessages.SearchOperator); }
            clauses.Add(new(path, value, phrase, prefix, excluded, alternative, start));
            positive |= !excluded;
            alternative = false;
        }
        if (!positive) { throw Invalid(alternative ? _text.LastIndexOf("OR", StringComparison.Ordinal) :
            clauses.Count == 0 ? 0 : clauses[^1].Start, ErrorMessages.SearchPositive); }
        return clauses;
    }

    internal TextQuery Compile(IReadOnlyList<Clause> clauses, DocumentIndexMetadata index, DocumentAggregateMemory memory)
    {
        var analyzer = DocumentTextAnalysis.Analyzer(index.AnalyzerId);
        TextQueryNode? result = null, include = null, exclude = null;
        int start = 0;
        try
        {
            foreach (var clause in clauses)
            {
                _token.ThrowIfCancellationRequested();
                start = clause.Start;
                if (clause.Alternative) { FinishAlternative(); }
                memory.Charge((256L + 192L * clause.Value.Length) * (clause.Path is null ? index.Paths.Count : 1));
                var analyzed = clause.Phrase ? TextQuery.ParsePhrase(analyzer, clause.Value) : TextQuery.ParsePlain(analyzer, clause.Value);
                if (analyzed.Root.Kind == TextQueryKind.Empty) { continue; }
                if (clause.Prefix && analyzed.Root.Kind != TextQueryKind.Operand)
                { throw Invalid(start, ErrorMessages.SearchOperator); }
                TextQueryNode? term = null;
                for (int i = 0; i < index.Paths.Count; i++)
                {
                    if (clause.Path is not null && clause.Path != index.Paths[i]) { continue; }
                    term = Combine(TextQueryKind.Or, term, Qualify(analyzed.Root, i, clause.Prefix));
                }
                if (clause.Excluded) { exclude = Combine(TextQueryKind.Or, exclude, term!); }
                else { include = Combine(TextQueryKind.And, include, term!); }
            }
            FinishAlternative();
            return result is null ? TextQuery.Empty : TextQuery.Create(result);
        }
        catch (TextException) { throw Invalid(start, ErrorMessages.SearchLimit); }

        void FinishAlternative()
        {
            if (include is not null)
            {
                if (exclude is not null)
                { include = TextQueryNode.Create(TextQueryKind.And, include, TextQueryNode.Create(TextQueryKind.Not, exclude)); }
                result = Combine(TextQueryKind.Or, result, include);
            }
            include = exclude = null;
        }

        TextQueryNode Qualify(TextQueryNode node, int ordinal, bool prefix)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node.Kind == TextQueryKind.Operand)
            { return TextQueryNode.Create(DocumentTextAnalysis.Term(index.Paths.Count, ordinal, node.Text!), isPrefix: prefix); }
            return TextQueryNode.Create(node.Kind, Qualify(node.Left!, ordinal, false),
                Qualify(node.Right!, ordinal, false), node.Kind == TextQueryKind.Phrase ? node.Distance : 1);
        }

        static TextQueryNode Combine(TextQueryKind kind, TextQueryNode? left, TextQueryNode right)
            => left is null ? right : TextQueryNode.Create(kind, left, right);
    }

    private DocumentPlanningException Invalid(int offset, string reason)
    {
        var location = _argument.Location;
        if (_argument is OqlLiteralExpression && location is not null)
        {
            var before = _text.AsSpan(0, offset);
            int line = location.StartLine + TokenLexer.CountLineBreaks(before);
            int position = location.Start + 1 + offset + before.Count('\'');
            location = Location.Create(line, line, position, position + 1);
        }
        return new DocumentPlanningException("CD02030", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.SearchSyntax, offset + 1, reason), location);
    }

    private sealed class DebugView
    {
        public DebugView(DocumentSearchQuery value) { _ = value; }
    }
}
