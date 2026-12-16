using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlRegexPattern
{
    internal long PositionBufferBytes(int inputLength) =>
        24L + 2 * MatchBufferLength(inputLength) + 24L + 4L * (inputLength + 1L);

    internal object? Evaluate(string function, string subject, string? replacement, int start, int occurrence,
        int endOption, int subexpression, CancellationToken token, Action<long> chargeAdditionalWork)
    {
        int count = 0;
        StringBuilder? result = null;
        int copied = 0;
        int firstEscape = -1;
        foreach (var (match, offsets, stride, begin, end) in Matches(subject, start, token, chargeAdditionalWork))
        {
            count++;
            if (function == "REGEXP_REPLACE" && (occurrence == 0 || count == occurrence))
            {
                if (result is null)
                {
                    result = new StringBuilder();
                    firstEscape = replacement!.IndexOf('\\');
                }
                Append(result, subject.AsSpan(copied, offsets[begin] - copied));
                AppendReplacement(result, replacement!, firstEscape, match, stride, subject, offsets, token, chargeAdditionalWork);
                copied = offsets[end];
                if (occurrence != 0) { break; }
            }
            else if (function is "REGEXP_INSTR" or "REGEXP_SUBSTR" && count == occurrence)
            {
                // setup_regexp_matches uses the whole-match slot for subexpr 1
                // when there are no parentheses. Replacement backrefs do not.
                int groupNumber = subexpression == 1 && match.Groups.Count == 1 ? 0 : subexpression;
                var group = match.Groups[groupNumber];
                if (!group.Success) { break; }
                int left = group.Index / stride;
                int right = (group.Index + group.Length) / stride;
                if (function == "REGEXP_INSTR") { return 1 + (endOption == 0 ? left : right); }
                return subject[offsets[left]..offsets[right]];
            }
        }
        token.ThrowIfCancellationRequested();
        if (function == "REGEXP_REPLACE")
        {
            if (result is null) { return subject; }
            Append(result, subject.AsSpan(copied));
            return result.ToString();
        }
        if (function == "REGEXP_COUNT") { return count; }
        return function == "REGEXP_INSTR" ? 0 : null;
    }

    // Report positions in Unicode scalars. The offset vector translates
    // capture and separator boundaries back to the original UTF-16 text.
    private IEnumerable<(Match Match, int[] Offsets, int Stride, int Begin, int End)> Matches(
        string subject, int start, CancellationToken token, Action<long> chargeAdditionalWork)
    {
        int length = SqlBuiltinScalarFunction.CountCharacters(subject, token);
        int search = start - 1;
        if (search <= length)
        {
            int stride = _markers + 2;
            var offsets = new int[length + 1];
            var encoded = string.Create(checked((int)MatchBufferLength(length)), (Pattern: this, subject, offsets),
                static (buffer, state) => state.Pattern.Encode(state.subject, buffer, state.offsets));
            while (search <= length)
            {
                token.ThrowIfCancellationRequested();
                var match = _regex.Match(encoded, search * stride);
                token.ThrowIfCancellationRequested();
                if (!match.Success) { break; }
                // Each encoded scalar begins with its boundary markers. An assertion
                // may consume only part of that prefix without consuming the scalar.
                int begin = match.Index / stride;
                int end = (match.Index + match.Length) / stride;
                yield return (match, offsets, stride, begin, end);
                search = begin == end ? end + 1 : end;
                if (search <= length)
                {
                    // A failed longer branch may already have examined the next
                    // search's prefix (e.g. a.*z|a). Bound that potential repeat work.
                    int examined = begin + Math.Min(_maximumWidth, length - begin);
                    if (examined > search) { chargeAdditionalWork((long)(examined - search) * WorkSize); }
                }
            }
        }
    }

    internal IEnumerable<object> Scan(string subject, bool split, bool global, CancellationToken token, Action<long> charge)
    {
        int copied = 0;
        foreach (var (match, offsets, stride, begin, end) in Matches(subject, 1, token, charge))
        {
            if (split)
            {
                // PostgreSQL ignores a zero-width separator at either edge or
                // immediately after another separator. Capture groups are irrelevant.
                if (begin < offsets.Length - 1 && offsets[end] > copied)
                {
                    yield return subject[copied..offsets[begin]];
                    copied = offsets[end];
                }
            }
            else
            {
                yield return Captures(match, offsets, stride, subject, token);
                if (!global) { yield break; }
            }
        }
        token.ThrowIfCancellationRequested();
        if (split) { yield return subject[copied..]; }
    }

    private static SqlArray Captures(Match match, int[] offsets, int stride, string subject, CancellationToken token)
    {
        int first = match.Groups.Count == 1 ? 0 : 1;
        using var result = new SqlArrayOperations.Result(SqlArrayFunction.TextElement,
            SqlJsonPathExecution.ForExpression(token), match.Groups.Count - first);
        for (int i = first; i < match.Groups.Count; i++)
        {
            var group = match.Groups[i];
            if (!group.Success) { result.Add(null); continue; }
            int left = offsets[group.Index / stride];
            int right = offsets[(group.Index + group.Length) / stride];
            result.AddText(subject.AsSpan(left, right - left));
        }
        return result.Complete();
    }

    private static void AppendReplacement(StringBuilder result, string template, int escape, Match match, int stride,
        string subject, int[] offsets, CancellationToken token, Action<long> chargeAdditionalWork)
    {
        int at = 0;
        while (escape >= 0 && escape + 1 < template.Length)
        {
            // An arbitrarily long series of missing backreferences can produce zero
            // characters, so bounding output alone cannot bound replacement work.
            token.ThrowIfCancellationRequested();
            chargeAdditionalWork(1);
            Append(result, template.AsSpan(at, escape - at));
            char next = template[escape + 1];
            if (next == '&' || next is >= '1' and <= '9')
            {
                var group = next == '&' ? match : match.Groups[next - '0'];
                if (group.Success)
                {
                    int left = offsets[group.Index / stride];
                    int right = offsets[(group.Index + group.Length) / stride];
                    Append(result, subject.AsSpan(left, right - left));
                }
                at = escape + 2;
            }
            else if (next == '\\')
            {
                Append(result, template.AsSpan(escape, 1));
                at = escape + 2;
            }
            else
            {
                // An unknown escape copies the backslash verbatim and reconsiders
                // the following character as literal replacement text.
                Append(result, template.AsSpan(escape, 1));
                at = escape + 1;
            }
            int following = template.AsSpan(at).IndexOf('\\');
            escape = following == -1 ? -1 : at + following;
        }
        Append(result, template.AsSpan(at));
    }

    private static void Append(StringBuilder builder, ReadOnlySpan<char> text)
    {
        SqlBuiltinScalarFunction.CheckLength((long)builder.Length + text.Length);
        builder.Append(text);
    }
}
