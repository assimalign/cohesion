// Operand quoting, modifier order and parentheses follow PostgreSQL REL_17_11 src/backend/utils/adt/tsquery.c.
// The PostgreSQL licence is in docs/POSTGRESQL_LICENSE.txt.
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

internal static class TextQueryRendering
{
    // A common token stream makes structural comparison agree with PostgreSQL's
    // associative rendering of AND/OR without sorting or copying child lists.
    internal static IEnumerable<(char Symbol, string? Text, TextWeightMask Mask, bool Prefix, int Distance)> Tokens(TextQueryNode root)
    {
        var stack = new Stack<(TextQueryNode Node, int Parent, bool Right, byte Stage)>();
        stack.Push((root, 0, false, 0));
        while (stack.TryPop(out var frame))
        {
            TextQueryNode node = frame.Node;
            int priority = node.Kind switch
            {
                TextQueryKind.Optional => 1,
                TextQueryKind.Or => 2,
                TextQueryKind.And => 3,
                TextQueryKind.Phrase => 4,
                TextQueryKind.Not => 5,
                _ => 6
            };
            bool wrap = priority < frame.Parent || (priority == frame.Parent && frame.Right &&
                node.Kind is TextQueryKind.Phrase or TextQueryKind.Optional);
            if (frame.Stage == 2)
            {
                yield return (')', null, 0, false, 0);
            }
            else if (frame.Stage == 1)
            {
                char symbol = node.Kind switch
                {
                    TextQueryKind.And => '&', TextQueryKind.Or => '|', TextQueryKind.Phrase => '<', _ => '?'
                };
                yield return (symbol, null, 0, false, node.Distance);
            }
            else if (node.Kind == TextQueryKind.Operand)
            {
                yield return ('v', node.Text, node.Weights, node.IsPrefix, 0);
            }
            else if (node.Kind != TextQueryKind.Empty)
            {
                if (wrap)
                {
                    yield return ('(', null, 0, false, 0);
                    stack.Push((node, 0, false, 2));
                }
                if (node.Kind == TextQueryKind.Not)
                {
                    yield return ('!', null, 0, false, 0);
                }
                else
                {
                    stack.Push((node.Right!, priority, true, 0));
                    stack.Push((node, 0, false, 1));
                }
                stack.Push((node.Left!, priority, false, 0));
            }
        }
    }

    internal static string Format(TextQueryNode node)
    {
        var output = new StringBuilder();
        foreach (var token in Tokens(node))
        {
            switch (token.Symbol)
            {
                case 'v':
                    output.Append('\'');
                    foreach (char c in token.Text!)
                    {
                        if (c is '\'' or '\\') { output.Append(c); }
                        output.Append(c);
                    }
                    output.Append('\'');
                    if (token.Mask != 0 || token.Prefix)
                    {
                        output.Append(':');
                        if (token.Prefix) { output.Append('*'); }
                        if ((token.Mask & TextWeightMask.A) != 0) { output.Append('A'); }
                        if ((token.Mask & TextWeightMask.B) != 0) { output.Append('B'); }
                        if ((token.Mask & TextWeightMask.C) != 0) { output.Append('C'); }
                        if ((token.Mask & TextWeightMask.D) != 0) { output.Append('D'); }
                    }
                    break;
                case '(': output.Append("( "); break;
                case ')': output.Append(" )"); break;
                case '!': output.Append('!'); break;
                case '?': output.Append(" <?> "); break;
                case '<':
                    if (token.Distance == 1) { output.Append(" <-> "); }
                    else { output.Append(" <").Append(token.Distance.ToString(CultureInfo.InvariantCulture)).Append("> "); }
                    break;
                default: output.Append(' ').Append(token.Symbol).Append(' '); break;
            }
        }
        return output.ToString();
    }
}
