using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Ide.Web.Internal;

internal static class HttpLanguage
{
    private static readonly string[] _methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS", "TRACE"];
    private static readonly string[] _headers =
        ["Accept", "Accept-Language", "Authorization", "Cache-Control", "Content-Type", "If-Match", "If-None-Match", "User-Agent"];

    internal static LanguageCompletionList Complete(HttpDocument document, int offset, IEnumerable<string> paths)
    {
        var line = document.Lines.LastOrDefault(line => line.Start <= offset);
        if (line.Text is null || line.Kind is LineKind.Separator or LineKind.Comment) { return new([]); }
        string prefix = line.Text[..Math.Min(offset - line.Start, line.Text.Length)].TrimStart();
        if (prefix.LastIndexOf("{{", StringComparison.Ordinal) > prefix.LastIndexOf("}}", StringComparison.Ordinal))
        {
            return new([.. document.Variables.Keys.Select(name => new LanguageCompletion(name, LanguageCompletionKind.Field))]);
        }
        if (line.Kind == LineKind.Request)
        {
            if (prefix.IndexOfAny([' ', '\t']) < 0)
            {
                return new([.. _methods.Select(name => new LanguageCompletion(name, LanguageCompletionKind.Keyword))]);
            }
            return new([.. paths.Distinct(StringComparer.Ordinal).Select(path => new LanguageCompletion(path, LanguageCompletionKind.Relation))]);
        }
        if (line.Kind == LineKind.Header && !prefix.Contains(':'))
        {
            return new([.. _headers.Select(name => new LanguageCompletion(name, LanguageCompletionKind.Field, InsertText: name + ": "))]);
        }
        return new([]);
    }

    internal static IReadOnlyList<LanguageToken> Classify(HttpDocument document, CancellationToken cancellationToken = default)
    {
        var tokens = new List<LanguageToken>();
        foreach (var line in document.Lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = line.Text.AsSpan().Trim();
            if (text.IsEmpty) { continue; }
            int start = line.Start + line.Text.Length - line.Text.AsSpan().TrimStart().Length;
            switch (line.Kind)
            {
                case LineKind.Separator:
                    tokens.Add(new(start, text.Length, LanguageTokenKind.Operator));
                    break;
                case LineKind.Comment:
                    tokens.Add(new(start, text.Length, LanguageTokenKind.Comment));
                    break;
                case LineKind.Declaration:
                case LineKind.Header:
                    int split = text.IndexOf(line.Kind == LineKind.Declaration ? '=' : ':');
                    var name = (split < 0 ? text : text[..split]).TrimEnd();
                    if (name.Length > 0)
                    {
                        AddValue(tokens, start, name, line.Kind == LineKind.Declaration
                            ? LanguageTokenKind.Variable : LanguageTokenKind.Property);
                    }
                    if (split >= 0) { AddValue(tokens, start + split + 1, text[(split + 1)..], LanguageTokenKind.String); }
                    break;
                case LineKind.Request:
                    int space = text.IndexOfAny(' ', '\t');
                    var first = space < 0 ? text : text[..space];
                    if (!first.StartsWith("/") && !first.StartsWith("{{") && !first.Contains("://", StringComparison.Ordinal))
                    {
                        tokens.Add(new(start, first.Length, LanguageTokenKind.Keyword));
                        start += first.Length;
                        text = text[first.Length..];
                    }
                    int version = text.LastIndexOf(" HTTP/", StringComparison.Ordinal);
                    AddValue(tokens, start, version < 0 ? text : text[..version], LanguageTokenKind.String);
                    break;
                case LineKind.Body:
                    AddValue(tokens, start, text, null);
                    break;
            }
        }
        return tokens;
    }

    private static void AddValue(List<LanguageToken> tokens, int start, ReadOnlySpan<char> text, LanguageTokenKind? kind)
    {
        int skip = text.Length - text.TrimStart().Length;
        start += skip;
        text = text[skip..];
        while (!text.IsEmpty)
        {
            int open = text.IndexOf("{{");
            int length = open < 0 ? text.Length : open;
            if (length > 0 && kind is { } color) { tokens.Add(new(start, length, color)); }
            if (open < 0) { break; }
            int close = text[(open + 2)..].IndexOf("}}");
            int end = close < 0 ? text.Length : open + close + 4;
            tokens.Add(new(start + open, end - open, LanguageTokenKind.Variable));
            text = text[end..];
            start += end;
        }
    }
}
