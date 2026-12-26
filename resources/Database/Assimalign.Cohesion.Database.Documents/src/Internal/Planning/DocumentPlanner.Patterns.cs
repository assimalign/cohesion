using System;
using System.Text;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    // The texts that can match a pattern which no document changes. All of them start with the text before
    // the first wildcard. Without a wildcard the range is this text alone and both limits belong to it.
    // Null when the pattern begins with a wildcard or matches nothing. The predicate itself decides then.
    private DocumentTextRange? LikeRange(OqlLikeExpression like, string? alias, string? elementVariable = null)
    {
        if (like.Negated || !IsKnown(like.Pattern, elementVariable) || like.Escape is not null && !IsKnown(like.Escape, elementVariable)) { return null; }
        int[]? tokens;
        try { tokens = (_outer ?? new DocumentExpressionEvaluator(alias, _parameters, _cancellationToken)).LikeTokens(like); }
        catch (DocumentPlanningException)
        {
            // As for every limit, the predicate raises the error where a document reaches it.
            return null;
        }
        if (tokens is null) { return null; }
        var start = new StringBuilder();
        int count = 0;
        // The replacement character also matches a broken surrogate, which has another place in the order.
        while (count < tokens.Length && tokens[count] >= 0 && tokens[count] != Rune.ReplacementChar.Value)
        { start.Append(new Rune(tokens[count++])); }
        string text = start.ToString();
        if (count == tokens.Length) { return new DocumentTextRange(new DocumentSeekBound(text, true), new DocumentSeekBound(text, true)); }
        if (count == 0) { return null; }
        return new DocumentTextRange(new DocumentSeekBound(text, true),
            After(tokens.AsSpan(0, count)) is { } end ? new DocumentSeekBound(end, false) : null);
    }

    // A range can hold most documents, which nobody knows of the start of a pattern. A page in the order of
    // the ids is full after total / matching documents for each row, on average. The collection is read when
    // that is sooner than the end of the index entries.
    private DocumentAccessPath WithoutBroadRange(DocumentLogicalPlan logical, DocumentAccessPath access)
    {
        if (access is not DocumentIndexPath path || PageMatches(logical, _catalog.GetDocumentCount(path.Index.CollectionId)) is not { } most) { return access; }
        var counted = Estimated(path);
        return Expected(counted) is not null || counted.Estimate!.Value.Count <= most ? counted : new DocumentScanPath { IdentityRange = access.IdentityRange };
    }

    // With more matching documents than this, a page in the order of the ids is full sooner when the
    // collection is read. Null when every match has to be read, and for EXISTS, which takes the first one of
    // the index: in the order of the ids it can be the last document.
    private static double? PageMatches(DocumentLogicalPlan logical, long documents)
        => logical.Limit is not { } limit || logical.AsksForAnyRow || logical.IsGrouped || HasWindows(logical.Query) || logical.Query.OrderBy.Count > 0 && !logical.OrdersByIdentity
            ? null : Math.Sqrt(((double)logical.Offset + limit) * documents);

    // The first text behind all texts that start with the scalars. Null when there is none. Ordinal order
    // compares UTF-16 units, so a scalar of two units stands between U+D7FF and U+E000.
    private static string? After(ReadOnlySpan<int> scalars)
    {
        int last = scalars.Length - 1;
        while (last >= 0 && scalars[last] == 0xFFFF) { last--; }
        if (last < 0) { return null; }
        var end = new StringBuilder();
        foreach (int scalar in scalars[..last]) { end.Append(new Rune(scalar)); }
        return end.Append(new Rune(scalars[last] switch { 0xD7FF => 0x10000, 0x10FFFF => 0xE000, int scalar => scalar + 1 })).ToString();
    }
}
