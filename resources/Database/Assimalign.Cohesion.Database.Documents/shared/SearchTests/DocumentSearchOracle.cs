using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

using Assimalign.Cohesion.Database.Types.Text;

// Deviates from the repo RootNamespace rule because both test assemblies compile
// this helper in the Documents test namespace. Each test owns its own oracle.
namespace Assimalign.Cohesion.Database.Documents.Tests;

// No posting storage, engine query parser, text matcher or ranking API. Keep the
// field ordinal separate from the spelling and reconstruct occurrences from JSON.
internal sealed class DocumentSearchOracle
{
    internal const double Tolerance = 0.000002;
    private readonly TextAnalyzer _analyzer;
    private readonly string[] _paths;
    private readonly Dictionary<string, Dictionary<Word, List<int>>> _documents = new(StringComparer.Ordinal);
    private readonly record struct Word(int Field, string Text);
    private sealed record Atom(int Field, bool Negative, bool Prefix, bool Phrase, (string Text, int At)[] Tokens);

    internal DocumentSearchOracle(TextAnalyzer analyzer, params string[] paths)
    { _analyzer = analyzer; _paths = paths; }

    internal void Remove(string id) => _documents.Remove(id);

    internal void Put(string id, string content)
    {
        using var json = JsonDocument.Parse(content);
        var words = _documents[id] = new();
        int offset = 0;
        for (int field = 0; field < _paths.Length; field++)
        {
            var value = json.RootElement;
            foreach (string step in _paths[field].Split('.'))
            {
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(step, out var child)) { value = child; }
                else { value = default; break; }
            }
            if (value.ValueKind == JsonValueKind.Array)
            { foreach (var child in value.EnumerateArray()) { Add(child); } }
            else { Add(value); }

            void Add(JsonElement item)
            {
                if (item.ValueKind != JsonValueKind.String) { return; }
                int last = 0;
                foreach (var term in _analyzer.Analyze(item.GetString()!).Lexemes)
                {
                    var key = new Word(field, term.Text);
                    if (!words.TryGetValue(key, out var occurrences)) { words.Add(key, occurrences = []); }
                    foreach (var position in term.Positions)
                    {
                        last = Math.Max(last, position.Position);
                        int at = Math.Min(16383, offset + position.Position);
                        if (occurrences.Count < 256 && (occurrences.Count == 0 || occurrences[^1] != at)) { occurrences.Add(at); }
                    }
                }
                offset += last + 1;
            }
        }
    }

    internal Dictionary<string, double> Evaluate(string text, string? defaultPath = null)
    {
        var alternatives = new List<List<Atom>> { new() };
        var operands = new Dictionary<Word, bool>();
        int cursor = 0;
        while (cursor < text.Length)
        {
            if (char.IsWhiteSpace(text[cursor])) { cursor++; continue; }
            if (text.AsSpan(cursor).StartsWith("OR ", StringComparison.Ordinal))
            { alternatives.Add([]); cursor += 3; continue; }
            bool negative = text[cursor] == '-';
            if (negative || text[cursor] == '+') { cursor++; }
            int end = text.IndexOf(' ', cursor);
            if (end < 0) { end = text.Length; }
            int colon = text.IndexOf(':', cursor, end - cursor);
            string? path = defaultPath;
            if (colon >= 0) { path = text[cursor..colon]; cursor = colon + 1; }
            bool phrase = text[cursor] == '"';
            if (phrase) { cursor++; end = text.IndexOf('"', cursor); }
            bool prefix = !phrase && text[end - 1] == '*';
            var value = text[cursor..(prefix ? end - 1 : end)];
            cursor = end + (phrase ? 1 : 0);
            var tokens = _analyzer.Analyze(value).Lexemes.SelectMany(term =>
                term.Positions.Select(position => (term.Text, At: position.Position))).OrderBy(t => t.At).ToArray();
            if (tokens.Length == 0) { continue; }
            int field = path is null ? -1 : Array.IndexOf(_paths, path);
            alternatives[^1].Add(new Atom(field, negative, prefix, phrase, tokens));
            for (int i = 0; i < _paths.Length; i++)
            {
                if (field >= 0 && i != field) { continue; }
                foreach (var token in tokens) { operands[new Word(i, token.Text)] = prefix; }
            }
        }

        var sorted = operands.OrderBy(o => o.Key.Field).ThenBy(o => o.Key.Text, _utf8).ToArray();
        bool proximity = sorted.Length > 1 && alternatives.Count == 1 &&
            (alternatives[0].Count > 1 || alternatives[0] is [{ Field: >= 0, Tokens.Length: > 1 }] ||
             _paths.Length == 1 && alternatives[0] is [{ Tokens.Length: > 1 }]);
        var results = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (id, words) in _documents)
        {
            bool match = false;
            foreach (var group in alternatives)
            {
                bool positive = false, valid = true;
                foreach (var atom in group)
                {
                    positive |= !atom.Negative;
                    if (Matches(atom, words) == atom.Negative) { valid = false; break; }
                }
                if (valid && positive) { match = true; break; }
            }
            if (match) { results.Add(id, Rank(words, sorted, proximity)); }
        }
        return results;
    }

    private bool Matches(Atom atom, Dictionary<Word, List<int>> words)
    {
        for (int field = 0; field < _paths.Length; field++)
        {
            if (atom.Field >= 0 && field != atom.Field) { continue; }
            var first = atom.Tokens[0];
            if (atom.Prefix)
            {
                foreach (var word in words.Keys)
                { if (word.Field == field && word.Text.StartsWith(first.Text, StringComparison.Ordinal)) { return true; } }
                continue;
            }
            if (!words.TryGetValue(new(field, first.Text), out var starts)) { continue; }
            foreach (int position in starts)
            {
                bool valid = true;
                foreach (var token in atom.Tokens)
                {
                    if (!words.TryGetValue(new(field, token.Text), out var occurrences) ||
                        atom.Phrase && !occurrences.Contains(position + token.At - first.At))
                    { valid = false; break; }
                }
                if (valid) { return true; }
            }
        }
        return false;
    }

    private static readonly IComparer<string> _utf8 = Comparer<string>.Create((left, right) =>
        Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right)));

    private static double Rank(Dictionary<Word, List<int>> words, KeyValuePair<Word, bool>[] operands, bool proximity)
    {
        double sum = 0, complement = 1;
        List<List<int>> previous = [];
        foreach (var (key, prefix) in operands)
        {
            IEnumerable<List<int>> matches = prefix ? words.Where(w => w.Key.Field == key.Field &&
                w.Key.Text.StartsWith(key.Text, StringComparison.Ordinal)).OrderBy(w => w.Key.Text, _utf8).Select(w => w.Value)
                : words.TryGetValue(key, out var exact) ? [exact] : [];
            List<int>? last = null;
            foreach (var positions in matches)
            {
                last = positions;
                if (!proximity)
                {
                    for (int n = 1; n <= positions.Count; n++) { sum += 0.1 / (n * n); }
                    continue;
                }
                foreach (var other in previous)
                {
                    foreach (int x in other)
                    {
                        foreach (int y in positions)
                        {
                            int distance = Math.Abs(x - y);
                            if (distance == 0) { continue; }
                            double attenuation = distance > 100 ? 1e-30 : 1 / (1.005 + 0.05 * Math.Exp(distance / 1.5 - 2));
                            complement *= 1 - 0.1 * Math.Sqrt(attenuation);
                        }
                    }
                }
            }
            if (last is not null) { previous.Add(last); }
        }
        return proximity ? Math.Max(1e-20, 1 - complement) : sum / (Math.PI * Math.PI / 6) / operands.Length;
    }
}
