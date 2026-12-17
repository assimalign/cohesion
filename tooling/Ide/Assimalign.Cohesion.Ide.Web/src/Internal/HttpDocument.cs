using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;

namespace Assimalign.Cohesion.Ide.Web.Internal;

internal enum LineKind { Request, Header, Body, Comment, Declaration, Separator }

internal readonly record struct HttpLine(int Start, string Text, string Ending, LineKind Kind)
{
    internal int End => Start + Text.Length;
}

internal sealed record HttpRequest(string Method, string Target, Version Version,
    List<KeyValuePair<string, string>> Headers, string Body, TextRange Range);

// The editor and Run both use these line boundaries. Only Run expands variables, and
// only in the chosen blocks, so an unfinished request elsewhere cannot block a send.
internal sealed class HttpDocument
{
    internal List<HttpLine> Lines { get; } = [];
    internal Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);

    internal HttpDocument(string text, CancellationToken cancellationToken = default)
    {
        var state = LineKind.Request;
        int start = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int end = text.AsSpan(start).IndexOfAny('\r', '\n');
            end = end < 0 ? text.Length : start + end;
            int next = end;
            if (next < text.Length && text[next] == '\r') { next++; }
            if (next < text.Length && text[next] == '\n') { next++; }
            string line = text[start..end];
            ReadOnlySpan<char> content = line.AsSpan().TrimStart();
            var kind = state;
            if (line.StartsWith("###", StringComparison.Ordinal))
            {
                kind = LineKind.Separator;
                state = LineKind.Request;
            }
            else if (content.StartsWith("#") || content.StartsWith("//"))
            {
                kind = LineKind.Comment;
            }
            else if (state != LineKind.Body && content.StartsWith("@"))
            {
                kind = LineKind.Declaration;
                int equals = content.IndexOf('=');
                if (equals > 1 && !content[1..equals].Trim().IsEmpty)
                {
                    Variables[content[1..equals].Trim().ToString()] = content[(equals + 1)..].Trim().ToString();
                }
            }
            else if (state == LineKind.Request && !content.IsEmpty)
            {
                state = LineKind.Header;
            }
            else if (state == LineKind.Header && content.IsEmpty)
            {
                state = LineKind.Body;
            }

            Lines.Add(new(start, line, text[end..next], kind));
            if (end == text.Length) { break; }
            start = next;
        }
    }

    internal IEnumerable<(HttpRequest? Request, ToolMessage? Error)> Select(int? start, int? end)
    {
        // A separator introduces the following block. Include EOF in the last caret interval.
        int first = 0;
        for (int i = 0; i <= Lines.Count; i++)
        {
            if (i < Lines.Count && Lines[i].Kind != LineKind.Separator) { continue; }
            int limit = i == Lines.Count ? int.MaxValue : Lines[i].Start;
            if (first < i && (start is null || start < limit
                && (start == end ? start >= Lines[first].Start : end > Lines[first].Start)))
            {
                var lines = Lines.GetRange(first, i - first)
                    .Where(line => line.Kind is not (LineKind.Separator or LineKind.Comment or LineKind.Declaration)).ToList();
                int head = lines.FindIndex(line => !string.IsNullOrWhiteSpace(line.Text));
                if (head >= 0)
                {
                    int last = lines.FindLastIndex(line => !string.IsNullOrWhiteSpace(line.Text));
                    var range = new TextRange(lines[head].Start, lines[last].End);
                    string? error = Parse(lines, head, last, range, out var request);
                    yield return (request, error is null ? null : new(ToolMessageSeverity.Error, error, Range: range));
                    if (start == end) { yield break; }
                }
            }
            first = i;
        }
    }

    private string? Parse(List<HttpLine> lines, int head, int last, TextRange range, out HttpRequest? request)
    {
        request = null;
        string[] words = lines[head].Text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        int count = words.Length;
        Version version = HttpVersion.Version11;
        if (words[^1].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
        {
            if (words[^1] == "HTTP/2") { version = HttpVersion.Version20; }
            else if (words[^1] != "HTTP/1.1") { return "Use HTTP/1.1 or HTTP/2."; }
            count--;
        }

        string method = count == 2 ? words[0] : "GET";
        if (count is not (1 or 2) || !IsToken(method))
        {
            return "Expected [METHOD] target [HTTP/1.1 or HTTP/2].";
        }
        if (Expand(words[count - 1], out string target) is { } targetError) { return targetError; }

        var headers = new List<KeyValuePair<string, string>>();
        var body = new StringBuilder();
        for (int i = head + 1; i <= last; i++)
        {
            var line = lines[i];
            if (line.Kind == LineKind.Body)
            {
                body.Append(line.Text);
                if (i < last) { body.Append(line.Ending); }
                continue;
            }
            if (string.IsNullOrWhiteSpace(line.Text)) { continue; }

            int colon = line.Text.IndexOf(':');
            if (colon <= 0) { return "Expected a header name followed by a colon, or a blank line before the body."; }
            if (Expand(line.Text[..colon], out string name) is { } nameError) { return nameError; }
            if (!IsToken(name)) { return "Invalid HTTP header name."; }
            if (Expand(line.Text[(colon + 1)..].Trim(), out string value) is { } error) { return error; }
            headers.Add(new(name, value));
        }
        if (Expand(body.ToString(), out string expanded) is { } bodyError) { return bodyError; }
        request = new(method, target, version, headers, expanded, range);
        return null;
    }

    private static bool IsToken(ReadOnlySpan<char> value)
        => !value.IsEmpty && !value.ContainsAnyExcept("!#$%&'*+-.^_~|0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ`");

    private string? Expand(string text, out string result)
    {
        result = text;
        int open = text.IndexOf("{{", StringComparison.Ordinal);
        if (open < 0) { return null; }
        var buffer = new StringBuilder();
        int start = 0;
        while (open >= 0)
        {
            int close = text.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0) { return "A variable is missing its closing braces."; }
            string name = text[(open + 2)..close].Trim();
            if (!Variables.TryGetValue(name, out string? value) || value.Length == 0)
            {
                return $"Variable '{name}' is undefined or empty.";
            }
            buffer.Append(text, start, open - start).Append(value);
            start = close + 2;
            open = text.IndexOf("{{", start, StringComparison.Ordinal);
        }
        result = buffer.Append(text, start, text.Length - start).ToString();
        return null;
    }
}
